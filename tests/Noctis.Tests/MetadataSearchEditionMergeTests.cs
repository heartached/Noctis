using Noctis.Models;
using Noctis.Services.MetadataSearch;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Lead review 11-30: a Deezer row merged with the wrong Apple clean/explicit edition. Probed
/// live 11-30 (scripts-1130-findonline/probe_explicit.log): Deezer does label the editions.
/// "Good Riddance (Deluxe)" explicit (album 451287215, UPC 602455796851) has album
/// explicit_content_lyrics 4 and its tracks explicit_content_cover 1; the clean one (451287865,
/// UPC 602455796875) has 3 and 3; both carry the same ISRC USUG12202345. Apple names them by
/// collectionExplicitness "explicit" / "cleaned". Responses replayed from the bench recordings.
/// </summary>
public class MetadataSearchEditionMergeTests
{
    private static string Recorded(string url)
        => MetadataSearchBenchTests.FixtureHandler.Recorded(url) ?? throw new InvalidOperationException("no recording for " + url);

    private static MetadataSearchService ReplayEngine()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "MetadataSearchBench");
        var http = new HttpClient(new MetadataSearchBenchTests.FixtureHandler(dir, dir, MetadataSearchBenchTests.FixtureMode.Replay));
        var fast = new RequestPacer(TimeSpan.Zero);
        return new MetadataSearchService(http, () => new AppSettings(), new IMetadataProvider[]
        {
            new DeezerProvider(http, null, fast), new AppleMusicProvider(http, null, fast), new MusicBrainzProvider(http, null, fast),
        });
    }

    [Fact]
    public void Deezer_ReadsWhichEditionATrackAndAnAlbumAre()
    {
        var explicitTrack = DeezerProvider.ParseTrack(Recorded("https://api.deezer.com/track/2321150925"))!;
        var cleanTrack = DeezerProvider.ParseTrack(Recorded("https://api.deezer.com/track/2321153755"))!;
        Assert.True(explicitTrack.ExplicitEdition);
        Assert.False(cleanTrack.ExplicitEdition);
        Assert.False(explicitTrack.Explicit); // the song itself is clean on both

        var onExplicit = DeezerProvider.ApplyAlbum(cleanTrack with { ExplicitEdition = null }, Recorded("https://api.deezer.com/album/451287215"));
        var onClean = DeezerProvider.ApplyAlbum(explicitTrack with { ExplicitEdition = null }, Recorded("https://api.deezer.com/album/451287865"));
        Assert.Equal((true, "602455796851"), (onExplicit.ExplicitEdition, onExplicit.Barcode));
        Assert.Equal((false, "602455796875"), (onClean.ExplicitEdition, onClean.Barcode));
    }

    [Fact]
    public async Task OwnersCase_EachMergedRow_HoldsOneEdition()
    {
        var q = new MetadataQuery
        {
            Title = "Difficult", Artist = "Gracie Abrams", Album = "Good Riddance (Deluxe)", AlbumArtist = "Gracie Abrams",
            Duration = TimeSpan.FromSeconds(257), TrackNumber = 8, TrackCount = 16, DiscNumber = 1, Year = 2023,
        };
        var result = await ReplayEngine().SearchAsync(q, TestContext.Current.CancellationToken);
        var rows = result.Candidates.Where(c => c.Album == "Good Riddance (Deluxe)").ToList();

        var explicitRow = Assert.Single(rows, c => c.ExplicitEdition == true);
        var cleanRow = Assert.Single(rows, c => c.ExplicitEdition == false);
        Assert.Contains("Apple Music", explicitRow.Provider);
        Assert.Contains("Apple Music", cleanRow.Provider);
        // Deezer's UPC rides with its own edition, never the other one's.
        Assert.NotEqual("602455796875", explicitRow.Barcode);
        Assert.NotEqual("602455796851", cleanRow.Barcode);
        if (explicitRow.Provider.Contains("Deezer")) Assert.Equal("602455796851", explicitRow.Barcode);
        if (cleanRow.Provider.Contains("Deezer")) Assert.Equal("602455796875", cleanRow.Barcode);
    }

    private static MetadataCandidate Song(string provider, string id) => new()
    {
        Provider = provider, ProviderId = id, Title = "Difficult", Artist = "Gracie Abrams",
        Album = "Good Riddance (Deluxe)", Duration = TimeSpan.FromSeconds(257), TrackCount = 16, Confidence = 0.9,
    };

    [Fact]
    public void Merger_NeverJoins_TwoEditions_TwoIsrcs_OrTwoBarcodes()
    {
        var apple = Song("Apple Music", "a");
        Assert.True(CandidateMerger.SameEntity(apple, Song("Deezer", "d"), albumScope: false));
        Assert.False(CandidateMerger.SameEntity(apple with { ExplicitEdition = true }, Song("Deezer", "d") with { ExplicitEdition = false }, false));
        Assert.False(CandidateMerger.SameEntity(apple with { Isrc = "USAT22203492" }, Song("Deezer", "d") with { Isrc = "USAT22203479" }, false));
        Assert.False(CandidateMerger.SameEntity(apple with { Barcode = "602455796851" }, Song("Deezer", "d") with { Barcode = "602455796875" }, false));
        // The same ISRC on two editions (Deezer gives both "Good Riddance" editions USUG12202345)
        // doesn't join them when their barcodes differ.
        Assert.False(CandidateMerger.SameEntity(apple with { Isrc = "USUG12202345", Barcode = "602455796851" },
            Song("Deezer", "d") with { Isrc = "USUG12202345", Barcode = "602455796875" }, false));
        // Album scope too.
        Assert.False(CandidateMerger.SameEntity(apple with { Barcode = "1" + "02455796851", TrackCount = 16 },
            Song("Deezer", "d") with { Barcode = "602455796875", TrackCount = 16 }, true));
    }

    [Fact]
    public void Merger_UnknownEdition_JoinsTheRowSharingItsIdentifier()
    {
        // Apple's explicit row knows its UPC (barcode lookup); a Deezer row of unknown
        // edition with that UPC joins it, not the larger clean group.
        var appleExplicit = Song("Apple Music", "e") with { ExplicitEdition = true, Barcode = "602455796851", Confidence = 0.95 };
        var appleClean = Song("Apple Music", "c") with { ExplicitEdition = false, Confidence = 0.94 };
        var mbClean = Song("MusicBrainz", "m") with { ExplicitEdition = false, Confidence = 0.93 };
        var deezer = Song("Deezer", "d") with { Barcode = "602455796851", Confidence = 0.92 };
        var groups = CandidateMerger.Group(new[] { appleExplicit, appleClean, mbClean, deezer }, albumScope: false);

        Assert.Contains(groups, g => g.Contains(appleExplicit) && g.Contains(deezer));
        Assert.Contains(groups, g => g.Contains(appleClean) && g.Contains(mbClean) && !g.Contains(deezer));
    }

    // ── Songwriters belong to the song (lead review 11-30) ──

    [Fact]
    public async Task OwnersCase_BothEditionRows_CarryTheSongsSongwriters()
    {
        var q = new MetadataQuery
        {
            Title = "Difficult", Artist = "Gracie Abrams", Album = "Good Riddance (Deluxe)", AlbumArtist = "Gracie Abrams",
            Duration = TimeSpan.FromSeconds(257), TrackNumber = 8, TrackCount = 16, DiscNumber = 1, Year = 2023,
        };
        var result = await ReplayEngine().SearchAsync(q, TestContext.Current.CancellationToken);
        var explicitRow = result.Candidates.Single(c => c.Album == "Good Riddance (Deluxe)" && c.ExplicitEdition == true);
        var cleanRow = result.Candidates.Single(c => c.Album == "Good Riddance (Deluxe)" && c.ExplicitEdition == false);

        Assert.NotEqual(string.Empty, explicitRow.Composer);
        Assert.Equal(explicitRow.Composer, cleanRow.Composer);
        // Only the songwriters: each row keeps its own release's barcode.
        Assert.NotEqual(explicitRow.Barcode, cleanRow.Barcode);
    }

    private static MetadataCandidate Take(string provider, string title, int seconds, string composer = "") => new()
    {
        Provider = provider, ProviderId = provider + title + seconds, Title = title, Artist = "Gracie Abrams",
        Duration = TimeSpan.FromSeconds(seconds), Composer = composer, Label = provider + " label",
    };

    [Fact]
    public void Songwriters_ComeOnlyFromTheSameRecording()
    {
        var donor = Take("MusicBrainz", "Difficult", 258, "Gracie Abrams, Aaron Dessner");
        var rows = new List<MetadataCandidate>
        {
            Take("Apple Music", "Difficult", 257),                 // same take, 1 s apart
            Take("Deezer", "Difficult (Live)", 275),                // a live take, another length
            Take("Apple Music", "Best", 257),                       // another song, same length
            Take("Deezer", "Difficult", 262),                       // 4 s apart
            Take("Deezer", "Difficult (feat. Aaron Dessner)", 258), // another credit: its own writers
        };
        var shared = MetadataSearchService.ShareSongwriters(rows, rows.Append(donor).ToList());

        Assert.Equal("Gracie Abrams, Aaron Dessner", shared[0].Composer);
        Assert.Equal("Apple Music label", shared[0].Label); // nothing else is borrowed
        Assert.Equal(string.Empty, shared[1].Composer);
        Assert.Equal(string.Empty, shared[2].Composer);
        Assert.Equal(string.Empty, shared[3].Composer);
        Assert.Equal(string.Empty, shared[4].Composer);
    }

    [Theory]
    [InlineData("explicit", true)]
    [InlineData("clean", false)]
    [InlineData("edited version", false)]
    [InlineData("Walmart exclusive", null)]
    [InlineData("", null)]
    public void MusicBrainz_EditionFromTheDisambiguation(string disambiguation, bool? expected)
        => Assert.Equal(expected, MusicBrainzProvider.EditionOf(disambiguation));
}
