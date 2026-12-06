using Noctis.Models;
using Noctis.Services.MetadataSearch;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-05, Find Metadata result rows. Responses replayed from the bench recordings
/// (cases "everything-i-wanted" and "whisper-my-name", recorded live 12-05).
///
/// Covers (screenshot 14.png): the 85 % "everything i wanted" row of 2020 showed the empty
/// placeholder. It is MusicBrainz's music video recording (451c3ea6…), placed on the release
/// "everything i wanted" (music video, 517f22cc…). Only the best MusicBrainz recording got a
/// release lookup and with it a Cover Art Archive URL; every other recording row came with no
/// cover URL at all (live probe 12-05: thumb empty), though CAA serves a cover for that
/// release's group (GET 307 → archive.org 302 → 200).
/// </summary>
public class MetadataSearchResultRowTests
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

    private static MetadataQuery EverythingIWanted() => new()
    {
        Title = "everything i wanted", Artist = "Billie Eilish", AlbumArtist = "Billie Eilish", Album = "everything i wanted",
        Duration = TimeSpan.FromSeconds(245), TrackNumber = 1, TrackCount = 1, Year = 2019,
    };

    private const string EverythingIWantedRecordingSearch =
        "https://musicbrainz.org/ws/2/recording?query=recording%3A%22everything%20i%20wanted%22%20AND%20artist%3A%22Billie%20Eilish%22%20AND%20release%3A%22everything%20i%20wanted%22&fmt=json&limit=15";

    [Fact]
    public void MusicBrainzRecordingRows_OfferTheirReleaseGroupsCover()
    {
        var rows = MusicBrainzProvider.ParseRecordings(Recorded(EverythingIWantedRecordingSearch), EverythingIWanted());

        var video = Assert.Single(rows, r => r.Candidate.ProviderId == "451c3ea6-45af-431f-83fd-eb7a194f7774").Candidate;
        Assert.Equal("music video", video.Edition);
        // The release group of the release it is placed on: CAA serves any edition's front there.
        Assert.Equal("https://coverartarchive.org/release-group/bf16775d-b2e2-4e8b-9122-ef80cda6e461/front-250", video.ArtworkThumbUrl?.AbsoluteUri);
        Assert.Equal("https://coverartarchive.org/release-group/bf16775d-b2e2-4e8b-9122-ef80cda6e461/front-1200", video.ArtworkUrl?.AbsoluteUri);
        Assert.All(rows.Where(r => r.ReleaseId.Length > 0), r => Assert.NotNull(r.Candidate.ArtworkThumbUrl));
    }

    /// <summary>The release group's front is a stand-in (another edition's cover, or a 404):
    /// a merged row takes a source's own cover of the release first.</summary>
    [Fact]
    public void MergedRow_PrefersASourcesOwnCover_OverAReleaseGroupStandIn()
    {
        var group = new MetadataCandidate
        {
            Provider = ProviderNames.MusicBrainz,
            ArtworkUrl = new Uri("https://coverartarchive.org/release-group/bf16775d-b2e2-4e8b-9122-ef80cda6e461/front-1200"),
            ArtworkThumbUrl = new Uri("https://coverartarchive.org/release-group/bf16775d-b2e2-4e8b-9122-ef80cda6e461/front-250"),
        };
        var deezer = new MetadataCandidate
        {
            Provider = ProviderNames.Deezer,
            ArtworkUrl = new Uri("https://cdn-images.dzcdn.net/images/cover/f2c30cdac11a89369b3e1a7b14abb7b3/1000x1000-000000-80-0-0.jpg"),
            ArtworkThumbUrl = new Uri("https://cdn-images.dzcdn.net/images/cover/f2c30cdac11a89369b3e1a7b14abb7b3/250x250-000000-80-0-0.jpg"),
        };
        Assert.Equal(deezer.ArtworkThumbUrl, CandidateMerger.Merge(new[] { group, deezer }).ArtworkThumbUrl);
        Assert.Equal(group.ArtworkThumbUrl, CandidateMerger.Merge(new[] { group, deezer with { ArtworkUrl = null, ArtworkThumbUrl = null } }).ArtworkThumbUrl);

        // A release's own Cover Art Archive front keeps its place before Deezer's.
        var release = group with
        {
            ArtworkUrl = new Uri("https://coverartarchive.org/release/dab93aea-d6d6-42b9-a1a8-26d025780e6d/front-1200"),
            ArtworkThumbUrl = new Uri("https://coverartarchive.org/release/dab93aea-d6d6-42b9-a1a8-26d025780e6d/front-250"),
        };
        Assert.Equal(release.ArtworkThumbUrl, CandidateMerger.Merge(new[] { release, deezer }).ArtworkThumbUrl);
    }

    [Fact]
    public async Task OwnersCase_EveryListedRow_HasACoverToLoad()
    {
        var result = await ReplayEngine().SearchAsync(EverythingIWanted(), TestContext.Current.CancellationToken);

        Assert.Contains(result.Candidates, c => c.Edition == "music video" && c.Year == 2020);
        Assert.All(result.Candidates, c => Assert.NotNull(c.ArtworkThumbUrl));
        // The release lookup of the best MusicBrainz row still names its own release's front.
        var single = Assert.Single(result.Candidates, c => c.Provider == ProviderNames.MusicBrainz && c.Edition.Length == 0);
        Assert.Contains("/release/", single.ArtworkThumbUrl!.AbsoluteUri);
    }
}
