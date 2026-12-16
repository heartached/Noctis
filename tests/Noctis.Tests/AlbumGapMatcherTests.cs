using System.Text.Json;
using Noctis.Services;
using Xunit;
using static Noctis.Services.AlbumGapMatcher;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-15 (Otter): the album page lists the songs of a partly owned album that the library
/// lacks. Checked against real Deezer answers read 12-16 (Fixtures/Deezer/MissingSongs: the
/// artist lists of The Weeknd, Kendrick Lamar, Taylor Swift and Daft Punk, and the track lists of
/// their look-alike editions). Correctness first: a wrong row is worse than none, so every doubt
/// (another edition, a reversed collector's edition, a song the release lacks, a compilation, a
/// second disc, no tags) must show nothing.
/// </summary>
public class AlbumGapMatcherTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Deezer", "MissingSongs");

    /// <summary>The artist's releases (real list) with the real track lists we have for some of them.</summary>
    internal static List<Release> Releases(long artistId)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, $"artist_{artistId}.albums.json")));
        var list = new List<Release>();
        foreach (var r in ArtistDiscographyService.ParseAlbums(doc.RootElement))
        {
            var tracks = Path.Combine(Dir, $"album_{r.DeezerId}.tracks.json");
            var songs = new List<ReleaseSong>();
            if (File.Exists(tracks))
            {
                using var t = JsonDocument.Parse(File.ReadAllText(tracks));
                songs = AlbumTracklistService.ParseTracks(t.RootElement)
                    .Select(s => new ReleaseSong(s.Title, s.Position, s.Disc, TimeSpan.FromSeconds(s.Seconds), s.Explicit)).ToList();
            }
            list.Add(new Release(r.DeezerId, r.Title, r.Kind, r.Explicit, r.CoverUrl, songs));
        }
        return list;
    }

    private const long Weeknd = 4050205, Kendrick = 525046, Taylor = 12246, DaftPunk = 27;

    private static OwnedSong S(string title, int number, int total, int seconds = 0)
        => new(title, number, 1, 1, total, TimeSpan.FromSeconds(seconds));

    private static Result Find(string album, string artist, long deezerArtist, params OwnedSong[] owned)
        => AlbumGapMatcher.Find(album, artist, owned, Releases(deezerArtist), Array.Empty<string>());

    // ── The right edition ──

    [Fact]
    public void AfterHours_ThreeOfFourteen_ListsTheElevenOthersInAlbumOrder()
    {
        var r = Find("After Hours", "The Weeknd", Weeknd,
            S("Alone Again", 1, 14, 251), S("Too Late", 2, 14, 240), S("Blinding Lights", 9, 14, 200));

        Assert.Equal(Verdict.Missing, r.Verdict);
        Assert.Equal(137272602, r.Release!.Id); // the 14-song album, not either deluxe
        Assert.Equal(new[] { 3, 4, 5, 6, 7, 8, 10, 11, 12, 13, 14 }, r.Songs.Select(s => s.Number));
        Assert.Equal("Hardest To Love", r.Songs[0].Title);
        Assert.Equal(TimeSpan.FromSeconds(211), r.Songs[0].Duration);
        Assert.Equal("Until I Bleed Out", r.Songs[^1].Title);
        Assert.DoesNotContain(r.Songs, s => s.Title.Contains("Bonus", StringComparison.Ordinal));
    }

    [Fact]
    public void AfterHoursDeluxe_TotalSeventeen_PicksThe17SongDeluxe_WithItsBonusTracks()
    {
        var r = Find("After Hours (Deluxe)", "The Weeknd", Weeknd,
            S("Alone Again", 1, 17), S("Nothing Compares (Bonus Track)", 15, 17));

        Assert.Equal(Verdict.Missing, r.Verdict);
        Assert.Equal(139881992, r.Release!.Id);
        Assert.Equal(15, r.Songs.Count);
        Assert.Contains(r.Songs, s => s.Title == "Final Lullaby (Bonus Track)" && s.Number == 17);
        Assert.DoesNotContain(r.Songs, s => s.Title.StartsWith("Save Your Tears (Remix", StringComparison.Ordinal)); // the 18-song one's
    }

    [Fact]
    public void AfterHours_NoTotalTag_ListsOnlySongsEveryEditionHas()
    {
        // Numbers but no total: the 14, 17 and 18-song releases all fit; the bonus tracks are on
        // some only, so only the songs on all of them are shown.
        var r = Find("After Hours", "The Weeknd", Weeknd, S("Alone Again", 1, 0), S("Heartless", 7, 0));

        Assert.Equal(Verdict.Missing, r.Verdict);
        Assert.Equal(12, r.Songs.Count);
        Assert.DoesNotContain(r.Songs, s => s.Number > 14);
    }

    [Fact]
    public void Damn_StandardOwner_GetsTheStandardOrder_NotTheReversedCollectorsEdition()
    {
        var r = Find("DAMN.", "Kendrick Lamar", Kendrick, S("BLOOD.", 1, 14, 118), S("DNA.", 2, 14, 185));

        Assert.Equal(Verdict.Missing, r.Verdict);
        Assert.Equal(39949511, r.Release!.Id);
        Assert.Equal("YAH.", r.Songs[0].Title);
        Assert.Equal(3, r.Songs[0].Number);
        Assert.Equal("DUCKWORTH.", r.Songs[^1].Title);
    }

    [Fact]
    public void Damn_CollectorsOwner_GetsTheReversedOrder()
    {
        var r = Find("DAMN. COLLECTORS EDITION.", "Kendrick Lamar", Kendrick, S("DUCKWORTH.", 1, 14), S("GOD.", 2, 14));

        Assert.Equal(58993682, r.Release!.Id);
        Assert.Equal("FEAR.", r.Songs[0].Title);
        Assert.Equal("BLOOD.", r.Songs[^1].Title);
    }

    [Fact]
    public void Damn_NoNumbers_BothOrdersFit_ShowsNothing()
    {
        var r = Find("DAMN.", "Kendrick Lamar", Kendrick, S("BLOOD.", 0, 14), S("DNA.", 0, 14));
        Assert.Equal(Verdict.Unsure, r.Verdict);
        Assert.Empty(r.Songs);
    }

    [Fact]
    public void Album1989_StandardOwner_GetsTheOriginalTitles()
    {
        var r = Find("1989", "Taylor Swift", Taylor, S("Blank Space", 2, 13), S("Style", 3, 13));

        Assert.Equal(302068167, r.Release!.Id);
        Assert.Equal(11, r.Songs.Count);
        Assert.Equal("Welcome To New York", r.Songs[0].Title);
        Assert.DoesNotContain(r.Songs, s => s.Title.Contains("Taylor", StringComparison.Ordinal));
    }

    [Fact]
    public void Album1989_TaylorsVersionOwner_GetsTaylorsVersionTitles()
    {
        var r = Find("1989 (Taylor's Version)", "Taylor Swift", Taylor,
            S("Welcome To New York (Taylor's Version)", 1, 21), S("Blank Space (Taylor's Version)", 2, 21));

        Assert.Equal(504180521, r.Release!.Id);
        Assert.Equal(19, r.Songs.Count);
        Assert.Equal("Style (Taylor's Version)", r.Songs[0].Title);
        Assert.Contains(r.Songs, s => s.Number == 21 && s.Title.StartsWith("Is It Over Now?", StringComparison.Ordinal));
    }

    [Fact]
    public void RandomAccessMemories_FeaturedCreditsWrittenDifferently_StillOwned_AndTheTwoDiscAnniversaryIgnored()
    {
        var r = Find("Random Access Memories", "Daft Punk", DaftPunk,
            S("Instant Crush", 5, 13, 337), S("Get Lucky (feat. Pharrell Williams & Nile Rodgers)", 8, 13, 369));

        Assert.Equal(Verdict.Missing, r.Verdict);
        Assert.Equal(6575789, r.Release!.Id); // plain titles, not the Drumless Edition's
        Assert.Equal(11, r.Songs.Count);
        Assert.DoesNotContain(r.Songs, s => s.Title.Contains("Get Lucky", StringComparison.Ordinal));
        Assert.DoesNotContain(r.Songs, s => s.Title.Contains("Drumless", StringComparison.Ordinal));
    }

    // ── Songs present under slightly different names are not missing ──

    [Fact]
    public void ShorterOrDecoratedOwnedTitles_AreNotListed()
    {
        var r = Find("After Hours", "The Weeknd", Weeknd,
            S("Repeat After Me", 12, 14), S("Save Your Tears - Explicit", 11, 14), S("Escape from L.A.", 6, 14),
            S("In Your Eyes (feat. Nobody)", 10, 14));

        Assert.Equal(Verdict.Missing, r.Verdict);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 7, 8, 9, 13, 14 }, r.Songs.Select(s => s.Number));
    }

    [Fact]
    public void ASongTheLibraryHasElsewhere_IsNotListed()
    {
        var r = AlbumGapMatcher.Find("After Hours", "The Weeknd",
            new[] { S("Alone Again", 1, 14), S("Too Late", 2, 14) }, Releases(Weeknd),
            new[] { "Blinding Lights (Radio Edit)", "Save Your Tears" });

        Assert.DoesNotContain(r.Songs, s => s.Title is "Blinding Lights" or "Save Your Tears");
        Assert.Equal(10, r.Songs.Count);
    }

    // ── Every doubt shows nothing ──

    [Fact]
    public void AnOwnedSongNotOnTheRelease_ShowsNothing()
    {
        // "Heartless" is track 7: numbered 3 it names another release (or bad tags).
        Assert.Equal(Verdict.NoMatch, Find("After Hours", "The Weeknd", Weeknd, S("Alone Again", 1, 14), S("Heartless", 3, 14)).Verdict);
        // A song the album does not have at all.
        Assert.Equal(Verdict.NoMatch, Find("After Hours", "The Weeknd", Weeknd, S("Alone Again", 1, 14), S("Starboy", 4, 14)).Verdict);
    }

    [Fact]
    public void OwnedTitleInAnotherScript_ShowsNothing()
        => Assert.Equal(Verdict.NoMatch,
            Find("After Hours", "The Weeknd", Weeknd, S("Alone Again", 1, 14), S("ブラインディング・ライツ", 9, 14)).Verdict);

    [Fact]
    public void ALengthFarFromTheRelease_ShowsNothing()
        // A six-minute "Alone Again" (a video with an intro?) is not the album's 4:12.
        => Assert.Equal(Verdict.NoMatch, Find("After Hours", "The Weeknd", Weeknd, S("Alone Again", 1, 14, 360), S("Too Late", 2, 14)).Verdict);

    [Fact]
    public void ATotalNoReleaseHas_ShowsNothing()
        => Assert.Equal(Verdict.NoMatch, Find("After Hours", "The Weeknd", Weeknd, S("Alone Again", 1, 15)).Verdict);

    [Fact]
    public void OnlyASingleOrCompilationOfThatTitle_ShowsNothing()
    {
        var single = new Release(1, "Blinding Lights", "single", false, "",
            new[] { new ReleaseSong("Blinding Lights", 1, 1, TimeSpan.FromSeconds(200), false), new ReleaseSong("Blinding Lights (Instrumental)", 2, 1, TimeSpan.FromSeconds(200), false) });
        var compile = single with { Id = 2, Kind = "compile" };
        var r = AlbumGapMatcher.Find("Blinding Lights", "The Weeknd", new[] { S("Blinding Lights", 1, 2) }, new[] { single, compile }, Array.Empty<string>());
        Assert.Equal(Verdict.NoMatch, r.Verdict);
    }

    [Theory]
    [InlineData("Unknown Album", "The Weeknd", Verdict.NoTags)]
    [InlineData("", "The Weeknd", Verdict.NoTags)]
    [InlineData("After Hours", "Unknown Artist", Verdict.NoTags)]
    [InlineData("After Hours", "", Verdict.NoTags)]
    [InlineData("After Hours", "Various Artists", Verdict.Compilation)]
    public void MissingTags_NeverLookedUp(string album, string artist, Verdict verdict)
        => Assert.Equal(verdict, AlbumGapMatcher.Precheck(album, artist, new[] { S("Alone Again", 1, 14) })!.Verdict);

    [Fact]
    public void Compilations_SecondDiscs_AndUntaggedSongs_NeverLookedUp()
    {
        Assert.Equal(Verdict.Compilation, AlbumGapMatcher.Precheck("After Hours", "The Weeknd",
            new[] { new OwnedSong("Alone Again", 1, TrackTotal: 14, IsCompilation: true) })!.Verdict);
        Assert.Equal(Verdict.MultiDisc, AlbumGapMatcher.Precheck("Random Access Memories", "Daft Punk",
            new[] { new OwnedSong("Horizon Ouverture", 1, Disc: 2, DiscCount: 2, TrackTotal: 9) })!.Verdict);
        Assert.Equal(Verdict.MultiDisc, AlbumGapMatcher.Precheck("Random Access Memories", "Daft Punk",
            new[] { new OwnedSong("Contact", 13, Disc: 1, DiscCount: 2, TrackTotal: 13) })!.Verdict);
        // Neither numbers nor a total: nothing to place the songs with.
        Assert.Equal(Verdict.NoTags, AlbumGapMatcher.Precheck("After Hours", "The Weeknd", new[] { S("Alone Again", 0, 0) })!.Verdict);
        Assert.Equal(Verdict.NoTags, AlbumGapMatcher.Precheck("After Hours", "The Weeknd", new[] { S("  ", 1, 14) })!.Verdict);
    }

    [Fact]
    public void TagsThatDisagree_NeverLookedUp()
    {
        Assert.Equal(Verdict.Unsure, AlbumGapMatcher.Precheck("After Hours", "The Weeknd",
            new[] { S("Alone Again", 1, 14), S("Too Late", 2, 17) })!.Verdict);
        Assert.Equal(Verdict.Unsure, AlbumGapMatcher.Precheck("After Hours", "The Weeknd",
            new[] { S("Alone Again", 1, 14), S("Too Late", 1, 14) })!.Verdict);
        Assert.Equal(Verdict.Unsure, AlbumGapMatcher.Precheck("After Hours", "The Weeknd",
            new[] { S("Alone Again", 15, 14) })!.Verdict);
    }

    [Fact]
    public void AnAlbumTheTotalSaysIsComplete_IsNeverLookedUp()
    {
        var owned = Enumerable.Range(1, 14).Select(n => S($"Song {n}", n, 14)).ToArray();
        Assert.Equal(Verdict.Complete, AlbumGapMatcher.Precheck("After Hours", "The Weeknd", owned)!.Verdict);
    }

    [Fact]
    public void NoReleases_Offline_ShowsNothing()
        => Assert.Equal(Verdict.NoMatch, AlbumGapMatcher.Find("After Hours", "The Weeknd",
            new[] { S("Alone Again", 1, 14) }, Array.Empty<Release>(), Array.Empty<string>()).Verdict);

    [Fact]
    public void EverySongOwned_ByTheRelease_ShowsNothing()
    {
        // No total tag, numbers given, every standard song there: the deluxe ones' bonus
        // tracks are not on every fitting release, so nothing is listed.
        var titles = new[] { "Alone Again", "Too Late", "Hardest To Love", "Scared To Live", "Snowchild", "Escape From LA", "Heartless",
            "Faith", "Blinding Lights", "In Your Eyes", "Save Your Tears", "Repeat After Me (Interlude)", "After Hours", "Until I Bleed Out" };
        var owned = titles.Select((t, i) => S(t, i + 1, 0)).ToArray();
        Assert.Equal(Verdict.Complete, Find("After Hours", "The Weeknd", Weeknd, owned).Verdict);
    }

    [Theory]
    [InlineData(200, 204, true)]
    [InlineData(200, 210, true)]
    [InlineData(200, 211, false)]
    [InlineData(600, 630, true)]
    [InlineData(600, 632, false)]
    [InlineData(0, 300, true)]
    public void Lengths(int a, int b, bool agree)
        => Assert.Equal(agree, LengthsAgree(TimeSpan.FromSeconds(a), TimeSpan.FromSeconds(b)));
}
