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

    /// <summary>11.png: two "Whisper My Name · Drake · ICEMAN · 100 % · 2026" rows. They are the
    /// two editions: Apple (US) sells only the clean one (trackExplicitness "cleaned"), merged
    /// with Deezer's clean track and MusicBrainz; Deezer alone has the explicit one
    /// (explicit_lyrics true, explicit_content_lyrics 1). The explicit row now carries the "E",
    /// the clean one says Clean.</summary>
    [Fact]
    public async Task WhisperMyName_TheExplicitEditionsRowCarriesTheBadge()
    {
        var q = new MetadataQuery
        {
            Title = "Whisper My Name", Artist = "Drake", AlbumArtist = "Drake", Album = "ICEMAN",
            Duration = TimeSpan.FromSeconds(223), TrackNumber = 3, TrackCount = 18, Year = 2026,
        };
        var result = await ReplayEngine().SearchAsync(q, TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Candidates.Count);

        var clean = Assert.Single(result.Candidates, c => c.ExplicitEdition == false);
        var dirty = Assert.Single(result.Candidates, c => c.ExplicitEdition == true);
        Assert.Contains(ProviderNames.AppleMusic, clean.Provider);
        Assert.Equal(ProviderNames.Deezer, dirty.Provider);
        Assert.False(clean.Explicit);
        Assert.True(dirty.Explicit);

        var cleanRow = new Noctis.ViewModels.MetadataSearch.CandidateItem(clean, albumScope: false);
        var dirtyRow = new Noctis.ViewModels.MetadataSearch.CandidateItem(dirty, albumScope: false);
        Assert.False(cleanRow.IsExplicit);
        Assert.True(dirtyRow.IsExplicit);
        Assert.Equal("Drake · Clean", cleanRow.ArtistText);
        Assert.Equal("Drake", dirtyRow.ArtistText);
    }

    /// <summary>Both editions score 100 % (the score saturates), and the tie went to the row
    /// more sources agree on: the clean one, even for a file carrying the explicit recording's
    /// ISRC (replayed 12-05: "ISRC match" on the second row). Its comparison then pre-ticked
    /// Explicit → Not explicit and the clean ISRC. The file's own edition wins the tie now: the
    /// row with its ISRC, else the row whose explicit flag matches the file's advisory.</summary>
    [Fact]
    public async Task WhisperMyName_TheFilesOwnEditionWinsTheTie()
    {
        var q = new MetadataQuery
        {
            Title = "Whisper My Name", Artist = "Drake", AlbumArtist = "Drake", Album = "ICEMAN",
            Duration = TimeSpan.FromSeconds(223), TrackNumber = 3, TrackCount = 18, Year = 2026,
        };
        var engine = ReplayEngine();
        var ct = TestContext.Current.CancellationToken;

        var byIsrc = await engine.SearchAsync(q with { Isrc = "USUG12602489" }, ct);
        Assert.True(byIsrc.Candidates[0].Explicit);
        Assert.Contains("ISRC match", byIsrc.Candidates[0].MatchNotes);

        var markedExplicit = await engine.SearchAsync(q with { Explicit = true }, ct);
        Assert.True(markedExplicit.Candidates[0].Explicit);
        var markedClean = await engine.SearchAsync(q with { Explicit = false }, ct);
        Assert.False(markedClean.Candidates[0].Explicit);
        // Nothing known about the file: as before, the row more sources agree on.
        var unknown = await engine.SearchAsync(q, ct);
        Assert.False(unknown.Candidates[0].Explicit);
    }

    /// <summary>Which field says "explicit", per source, on recorded responses: Apple's
    /// trackExplicitness (songs) / collectionExplicitness (albums), Deezer's explicit_lyrics.
    /// MusicBrainz has no such flag (only an edition word, "explicit"), so a MusicBrainz-only
    /// row shows no badge; its edition word stays in the text unless a badge says it.</summary>
    [Fact]
    public void ExplicitFlag_PerSource()
    {
        var apple = AppleMusicProvider.ParseSongs(Recorded(
            "https://itunes.apple.com/search?term=Drake%20Whisper%20My%20Name&media=music&entity=song&country=us&limit=15"));
        Assert.Contains(apple, c => c.Album == "ICEMAN" && c.Explicit == false && c.ExplicitEdition == false);

        var deezer = DeezerProvider.ParseTrack(Recorded("https://api.deezer.com/track/4022917761"))!;
        Assert.True(deezer.Explicit);

        var mbOnly = new MetadataCandidate { Provider = ProviderNames.MusicBrainz, Title = "HUMBLE.", Artist = "Kendrick Lamar", Edition = "explicit", ExplicitEdition = true };
        var row = new Noctis.ViewModels.MetadataSearch.CandidateItem(mbOnly, albumScope: false);
        Assert.False(row.IsExplicit);
        Assert.Equal("Kendrick Lamar · Explicit", row.ArtistText);
        // Merged with a source that marks the song explicit: the badge, and no second "Explicit".
        var merged = new Noctis.ViewModels.MetadataSearch.CandidateItem(mbOnly with { Explicit = true }, albumScope: false);
        Assert.True(merged.IsExplicit);
        Assert.Equal("Kendrick Lamar", merged.ArtistText);
    }

    /// <summary>Owner 12-05, "more details in Find Metadata": the one Advanced Details box a
    /// source fills that the tab did not offer is the catalog number (MusicBrainz label-info;
    /// 16 of 31 recorded release lookups carry one; Apple and Deezer have none).</summary>
    [Fact]
    public void MusicBrainzRelease_CarriesItsCatalogNumber()
    {
        const string xx = "https://musicbrainz.org/ws/2/release/8dfe0083-30f6-4929-9400-b566f3c03b9a?fmt=json&inc=labels+recordings+artist-credits+isrcs+release-groups+genres";
        var release = MusicBrainzProvider.ParseRelease(Recorded(xx))!;
        Assert.Equal("XLCD450", release.CatalogNumber);
        // A track placed on that release takes it too, and a merged row keeps MusicBrainz's.
        var onRelease = MusicBrainzProvider.ApplyRelease(new MetadataCandidate { Provider = ProviderNames.MusicBrainz, Title = "Intro" }, Recorded(xx));
        Assert.Equal("XLCD450", onRelease.CatalogNumber);
        var merged = CandidateMerger.Merge(new[] { onRelease, new MetadataCandidate { Provider = ProviderNames.Deezer, Title = "Intro" } });
        Assert.Equal("XLCD450", merged.CatalogNumber);
        // MusicBrainz's "[none]" is no number.
        Assert.Equal(string.Empty, MusicBrainzProvider.ParseRelease(
            """{"id":"x","title":"t","label-info":[{"catalog-number":"[none]","label":{"name":"L"}}]}""")!.CatalogNumber);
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
