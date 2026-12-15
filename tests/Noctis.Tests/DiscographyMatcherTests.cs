using System.Diagnostics;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #277: which of the artist's Deezer releases are not in the library. The worst outcome is
/// a tile that says "not in your library" for something the user owns, so every doubt reads as
/// owned: other editions, remasters, " - Single" names, anniversary reissues, a single whose song
/// the library has.
/// </summary>
public class DiscographyMatcherTests
{
    private readonly ITestOutputHelper _o;
    public DiscographyMatcherTests(ITestOutputHelper o) => _o = o;

    private static long s_id = 1000;

    private static DiscographyRelease R(string title, string kind = "album", string date = "2000-01-01")
        => new() { DeezerId = Interlocked.Increment(ref s_id), Title = title, Kind = kind, ReleaseDate = date };

    private static bool IsMissing(string deezerTitle, string kind, string[] ownedReleases, string[]? ownedSongs = null)
    {
        var gaps = DiscographyMatcher.Missing(new[] { R(deezerTitle, kind) }, ownedReleases, ownedSongs ?? Array.Empty<string>());
        return gaps.Count == 1;
    }

    /// <summary>Deezer title, its kind, the library's release title: owned (true) or missing.</summary>
    [Theory]
    // Editions and remasters of an owned album (the issue's "deluxe versions and reissues").
    [InlineData("Bad (Remastered)", "album", "Bad", true)]
    [InlineData("Bad 25th Anniversary", "album", "Bad", true)]
    [InlineData("Thriller 40", "album", "Thriller", true)]
    [InlineData("Thriller 25 Super Deluxe Edition", "album", "Thriller", true)]
    [InlineData("Random Access Memories (10th Anniversary Edition)", "album", "Random Access Memories", true)]
    [InlineData("Random Access Memories (Drumless Edition)", "album", "Random Access Memories", true)]
    [InlineData("Homework (25th Anniversary Edition)", "album", "Homework", true)]
    [InlineData("Abbey Road (Remastered 2009)", "album", "Abbey Road", true)]
    [InlineData("Abbey Road - Remastered 2019", "album", "Abbey Road", true)]
    [InlineData("Rumours [Expanded]", "album", "Rumours", true)]
    [InlineData("Born to Die (Bonus Track Version)", "album", "Born To Die", true)]
    [InlineData("1989 (Deluxe Edition)", "album", "1989", true)]
    [InlineData("1989 Deluxe", "album", "1989", true)]
    [InlineData("Nevermind (Super Deluxe Edition)", "album", "Nevermind [Remastered]", true)]
    [InlineData("TRON: Legacy - The Complete Edition (Original Motion Picture Soundtrack)", "album", "TRON: Legacy", true)]
    // The owned copy is the edition, Deezer has the plain one.
    [InlineData("Good Riddance", "album", "Good Riddance (Deluxe)", true)]
    [InlineData("Lover", "album", "Lover - Single", true)]
    // Case, accents, punctuation, spacing, "&", width, Vol./Pt.
    [InlineData("Harder, Better, Faster, Stronger", "single", "Harder Better Faster Stronger", true)]
    [InlineData("EL ÚLTIMO TOUR DEL MUNDO", "album", "El Ultimo Tour Del Mundo", true)]
    [InlineData("Simon & Garfunkel's Greatest Hits", "album", "Simon and Garfunkel's Greatest Hits", true)]
    [InlineData("Musique, Vol. 1", "album", "Musique Volume 1", true)]
    [InlineData("Ｈｅｌｌｏ", "album", "Hello", true)]
    // " - Single" / " - EP" naming of the files.
    [InlineData("Da Funk", "single", "Da Funk - Single", true)]
    [InlineData("Burnin'", "ep", "Burnin' - EP", true)]
    // Non-Latin titles keep their letters: the same title is owned, another is not.
    [InlineData("夜に駆ける", "single", "夜に駆ける", true)]
    [InlineData("夜に駆ける", "single", "群青", false)]
    [InlineData("Рукава", "album", "рукава", true)]
    [InlineData("فوق السحاب", "album", "فوقَ السحاب", true)]
    // A title that is only symbols is compared as written, never as one empty key.
    [InlineData("÷", "album", "÷", true)]
    [InlineData("÷", "album", "+", false)]
    // A title that is only an edition word stays itself.
    [InlineData("Deluxe", "album", "Deluxe", true)]
    [InlineData("Deluxe", "album", "Thriller", false)]
    [InlineData("(Deluxe)", "album", "Something Else", false)]
    // Really different releases stay missing.
    [InlineData("Human After All (Remixes)", "album", "Human After All", false)]
    [InlineData("Alive 2007", "album", "Alive 1997", false)]
    [InlineData("Live at Wembley (Live)", "album", "Live at Wembley '86", false)]
    [InlineData("Off the Wall", "album", "Thriller", false)]
    [InlineData("Greatest Hits Vol. 2", "album", "Greatest Hits Vol. 1", false)]
    [InlineData("Blink-182", "album", "Blink", false)]
    [InlineData("Something Special", "album", "Something", false)]
    [InlineData("Invincible", "album", "Invisible", false)]
    public void Owned_OrMissing(string deezerTitle, string kind, string owned, bool isOwned)
        => Assert.Equal(!isOwned, IsMissing(deezerTitle, kind, new[] { owned }));

    /// <summary>A single and an album share a title: owning either one hides both (a local
    /// "single" can be a partly downloaded album, the kind comes from the file count).</summary>
    [Fact]
    public void SingleAndAlbumOfTheSameTitle_OwningEitherHidesBoth()
    {
        var deezer = new[] { R("Bad", "album", "1987-08-31"), R("Bad", "single", "1987-09-14") };
        Assert.Equal(0, DiscographyMatcher.Missing(deezer, new[] { "Bad" }, Array.Empty<string>()).Count);
        Assert.Equal(0, DiscographyMatcher.Missing(deezer, new[] { "Bad - Single" }, Array.Empty<string>()).Count);
        // Neither owned: one tile in each group.
        var gaps = DiscographyMatcher.Missing(deezer, new[] { "Thriller" }, Array.Empty<string>());
        Assert.Equal(new[] { "Bad" }, gaps.Albums.Select(r => r.Title));
        Assert.Equal(new[] { "Bad" }, gaps.Singles.Select(r => r.Title));
    }

    /// <summary>A single or EP whose song the library has (on an album, a compilation) is owned;
    /// an album named like an owned song is not.</summary>
    [Theory]
    [InlineData("Billie Jean", "single", true)]
    [InlineData("Get Lucky (feat. Pharrell Williams & Nile Rodgers)", "single", true)]
    [InlineData("Get Lucky (Radio Edit - feat. Pharrell Williams and Nile Rodgers)", "single", true)]
    [InlineData("Thriller (Steve Aoki Midnight Hour Remix)", "single", true)]
    [InlineData("Around the World", "ep", true)]
    [InlineData("Thriller", "album", false)]
    [InlineData("Human Nature", "single", false)]
    public void SingleWhoseSongIsOwned_IsOwned(string deezerTitle, string kind, bool isOwned)
    {
        var songs = new[] { "Billie Jean", "Get Lucky", "Thriller", "Around the World" };
        Assert.Equal(!isOwned, IsMissing(deezerTitle, kind, new[] { "Number Ones" }, songs));
    }

    /// <summary>Deezer lists one album several times (editions, remasters, clean / explicit): one
    /// tile, the plain-titled one, else the earliest; newest first in each group.</summary>
    [Fact]
    public void DeezerDuplicates_FoldToOneTile_PlainTitleFirst_NewestFirst()
    {
        var deezer = new[]
        {
            R("Random Access Memories (Drumless Edition)", "album", "2023-11-17"),
            R("Homework (25th Anniversary Edition)", "album", "1997-01-20"),
            R("Random Access Memories", "album", "2013-05-17"),
            R("Random Access Memories (10th Anniversary Edition)", "album", "2023-05-12"),
            R("Homework", "album", "1997-01-16"),
            R("Discovery", "album", "2001-03-07"),
            R("Discovery", "album", "2001-03-12"),          // the explicit twin
            R("Harder, Better, Faster, Stronger", "single", "2010-04-05"),
            R("Harder, Better, Faster, Stronger", "single", "2001-10-19"),
            R("Revolution 909", "ep", "2005-01-21"),
            R("Musique (Remastered)", "compile", "2006-03-31"),
            R("Musique (Deluxe)", "compile", "2007-01-01"),
        };
        var gaps = DiscographyMatcher.Missing(deezer, Array.Empty<string>(), Array.Empty<string>());

        Assert.Equal(new[] { "Random Access Memories", "Musique (Remastered)", "Discovery", "Homework" }, gaps.Albums.Select(r => r.Title));
        Assert.Equal("2013-05-17", gaps.Albums[0].ReleaseDate);
        Assert.Equal("2001-03-07", gaps.Albums[2].ReleaseDate);   // the earliest of the twins
        Assert.Equal("1997-01-16", gaps.Albums[3].ReleaseDate);
        Assert.Equal(new[] { "Revolution 909", "Harder, Better, Faster, Stronger" }, gaps.Singles.Select(r => r.Title));
        Assert.Equal("2001-10-19", gaps.Singles[1].ReleaseDate);
    }

    [Fact]
    public void UndatedReleases_GoLast()
    {
        var deezer = new[] { R("Old", "album", ""), R("New", "album", "2020-01-01"), R("Mid", "album", "2010") };
        var gaps = DiscographyMatcher.Missing(deezer, Array.Empty<string>(), Array.Empty<string>());
        Assert.Equal(new[] { "New", "Mid", "Old" }, gaps.Albums.Select(r => r.Title));
    }

    [Fact]
    public void EverythingOwned_IsNoGap_AndNothingListed_IsNoGap()
    {
        var deezer = new[] { R("Thriller"), R("Bad (Remastered)"), R("Billie Jean", "single") };
        Assert.Equal(0, DiscographyMatcher.Missing(deezer, new[] { "Thriller", "Bad" }, new[] { "Billie Jean" }).Count);
        Assert.Same(DiscographyMatcher.Gaps.None, DiscographyMatcher.Missing(Array.Empty<DiscographyRelease>(), new[] { "Bad" }, Array.Empty<string>()));
    }

    [Theory]
    [InlineData("Bad (Remastered)", "bad")]
    [InlineData("Bad 25th Anniversary", "bad")]
    [InlineData("Thriller 25 Super Deluxe Edition", "thriller25")]
    [InlineData("Harder, Better, Faster, Stronger", "harderbetterfasterstronger")]
    [InlineData("Abbey Road - Remastered 2019", "abbeyroad")]
    [InlineData("Remastered", "remastered")]
    [InlineData("", "")]
    [InlineData("÷", "÷")]
    public void Key_Examples(string title, string key) => Assert.Equal(key, DiscographyMatcher.Key(title));

    /// <summary>Cost (#277 "not too hard on the app"): 300 Deezer releases against 200 library
    /// releases and 3,000 songs. Runs off the UI thread in the page; measured here.</summary>
    [Fact]
    public void Missing_300Against200_IsCheap()
    {
        var words = new[] { "Night", "Blue", "Echo", "River", "Gold", "Static", "Paper", "Glass", "Summer", "Ghost" };
        string Title(int i) => $"{words[i % 10]} {words[(i / 10) % 10]} {i}";
        var suffixes = new[] { "", " (Deluxe Edition)", " (Remastered 2011)", " - Single", " [Expanded]" };
        var deezer = Enumerable.Range(0, 300).Select(i => R(Title(i) + suffixes[i % 5], i % 3 == 0 ? "single" : "album", $"{1980 + i % 40}-01-01")).ToList();
        var owned = Enumerable.Range(0, 200).Select(i => Title(i * 2)).ToList();
        var songs = Enumerable.Range(0, 3000).Select(i => $"Song {i} (feat. Someone)").ToList();

        DiscographyMatcher.Missing(deezer, owned, songs); // warm the regexes
        var sw = Stopwatch.StartNew();
        const int runs = 5;
        DiscographyMatcher.Gaps gaps = DiscographyMatcher.Gaps.None;
        for (var i = 0; i < runs; i++) gaps = DiscographyMatcher.Missing(deezer, owned, songs);
        var ms = sw.Elapsed.TotalMilliseconds / runs;
        _o.WriteLine($"300 Deezer x 200 owned x 3000 songs: {ms:0.0} ms per comparison, {gaps.Count} missing");
        Assert.Equal(150, gaps.Count);
        Assert.True(ms < 250, $"{ms:0} ms");
    }
}
