using System.Net;
using System.Text;
using Noctis.Models;
using Noctis.Services.MetadataSearch;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-30: "a lot of things aren't being fetched/searched correctly … only the correct
/// track title and artist title" and "MusicBrainz offline". The owner's own case (Difficult ·
/// Gracie Abrams · Difficult - Single, UPC 00602448633637) against the responses recorded for
/// the bench (Fixtures/MetadataSearchBench), the relevance rule, the barcode lookups, the
/// storefront by script, MusicBrainz's load shedding and results as each source answers.
/// </summary>
public class MetadataSearchRelevanceTests
{
    private static MetadataSearchService ReplayEngine()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "MetadataSearchBench");
        var http = new HttpClient(new MetadataSearchBenchTests.FixtureHandler(dir, dir, MetadataSearchBenchTests.FixtureMode.Replay));
        var fast = new RequestPacer(TimeSpan.Zero);
        return new MetadataSearchService(http, () => new AppSettings(), new IMetadataProvider[]
        {
            new DeezerProvider(http, null, fast),
            new AppleMusicProvider(http, null, fast),
            new MusicBrainzProvider(http, null, fast),
        });
    }

    private static readonly MetadataQuery Difficult = new()
    {
        Title = "Difficult", Artist = "Gracie Abrams", Album = "Difficult - Single", AlbumArtist = "Gracie Abrams",
        Duration = TimeSpan.FromSeconds(258), TrackNumber = 1, TrackCount = 1, Year = 2022, Barcode = "00602448633637",
    };

    // ── The owner's case ──

    [Fact]
    public async Task OwnersCase_TheSingleTheFileCarriesTheUpcOf_RanksFirst_AndOnlyThatSongIsListed()
    {
        var result = await ReplayEngine().SearchAsync(Difficult, TestContext.Current.CancellationToken);

        var top = result.Candidates[0];
        Assert.Equal("Difficult - Single", top.Album);
        Assert.Equal(2022, top.Year);
        Assert.Equal(1, top.TrackCount);
        Assert.Contains("Barcode match", top.MatchNotes);
        Assert.Contains("Apple Music", top.Provider);
        // Before: 22 rows, 18 of them other songs ("Lost in It", "Best") or other artists
        // (Piano Dreamers, Aerosmith's "Dream On", Tyler Hubbard).
        Assert.All(result.Candidates, c =>
        {
            Assert.Equal("Difficult", c.Title);
            Assert.Equal("Gracie Abrams", c.Artist);
        });
    }

    [Fact]
    public async Task OwnersCase_WithoutTheBarcode_StillListsOnlyThatSong()
    {
        var result = await ReplayEngine().SearchAsync(Difficult with { Barcode = "" }, TestContext.Current.CancellationToken);

        Assert.NotEmpty(result.Candidates);
        Assert.All(result.Candidates, c => Assert.True(Relevance.TitleMatches("Difficult", c.Title) && c.Artist == "Gracie Abrams", c.Title + " · " + c.Artist));
    }

    // ── Apple: barcode lookup, storefront ──

    [Fact]
    public void Apple_BarcodeLookup_OfASingleWithNoSongRow_StandsForItsSong()
    {
        // Verified 11-30: lookup?upc=00602448633637 returns only the collection.
        var json = MetadataSearchBenchTests.FixtureHandler.Recorded("https://itunes.apple.com/lookup?upc=00602448633637&entity=song&country=us");
        var c = AppleMusicProvider.ParseBarcodeLookup(json, Difficult)!;

        Assert.Equal("Difficult", c.Title);
        Assert.Equal("Difficult - Single", c.Album);
        Assert.Equal("Gracie Abrams", c.Artist);
        Assert.Equal("2022-10-07", c.ReleaseDate);
        Assert.Equal((1, 1, 1, 1), (c.TrackNumber, c.TrackCount, c.DiscNumber, c.DiscCount));
        Assert.Equal("00602448633637", c.Barcode);
        Assert.StartsWith("℗ 2022 Gracie Abrams", c.Copyright);
        Assert.NotNull(c.ArtworkUrl);
    }

    [Fact]
    public void Apple_BarcodeLookup_OfAnAlbum_PicksTheSongByTitle()
    {
        const string json = """
            {"resultCount":3,"results":[
             {"wrapperType":"collection","collectionId":10,"collectionName":"Album","artistName":"A","trackCount":2,"releaseDate":"2020-01-01T08:00:00Z","copyright":"c"},
             {"wrapperType":"track","kind":"song","trackId":11,"collectionId":10,"trackName":"One","artistName":"A","collectionName":"Album","trackNumber":1,"trackCount":2,"discNumber":1,"discCount":1},
             {"wrapperType":"track","kind":"song","trackId":12,"collectionId":10,"trackName":"Two","artistName":"A","collectionName":"Album","trackNumber":2,"trackCount":2,"discNumber":1,"discCount":1}]}
            """;
        var c = AppleMusicProvider.ParseBarcodeLookup(json, new MetadataQuery { Title = "Two", Barcode = "123456789012" })!;
        Assert.Equal("12", c.ProviderId);
        Assert.Equal("123456789012", c.Barcode);
        Assert.Equal("c", c.Copyright);
        // Another song of the release: not this file's track.
        Assert.Null(AppleMusicProvider.ParseBarcodeLookup(json, new MetadataQuery { Title = "Three", Barcode = "1" }));
    }

    [Theory]
    [InlineData("紅蓮華", "LiSA", "jp")]
    [InlineData("プラスティック・ラブ", "竹内まりや", "jp")]
    [InlineData("Кукла колдуна", "Король и Шут", "ru")]
    [InlineData("밤편지", "아이유", "us")]
    [InlineData("تملي معاك", "عمرو دياب", "us")]
    [InlineData("Difficult", "Gracie Abrams", "us")]
    public void Apple_Storefront_FollowsTheQuerysScript(string title, string artist, string expected)
        => Assert.Equal(expected, AppleMusicProvider.Storefront(new MetadataQuery { Title = title, Artist = artist }));

    [Fact]
    public void Deezer_BarcodeVariants_CoverUpcEanAndGtin14()
    {
        Assert.Equal(new[] { "602448633637", "0602448633637" }, DeezerProvider.BarcodeVariants("00602448633637"));
        Assert.Equal(new[] { "4547366414592" }, DeezerProvider.BarcodeVariants("4547366414592"));
        Assert.Empty(DeezerProvider.BarcodeVariants("12"));
    }

    // ── Relevance ──

    [Theory]
    [InlineData("Don’t Stop Me Now", "Don't Stop Me Now")]
    [InlineData("Peaches (feat. Daniel Caesar & Giveon)", "Peaches")]
    [InlineData("Bohemian Rhapsody - Remastered 2011", "Bohemian Rhapsody")]
    [InlineData("Hotel California (Live)", "Hotel California (Live On MTV, 1994)")]
    [InlineData("Lose Yourself", "Lose Yourself (From \"8 Mile\" Soundtrack)")]
    [InlineData("Gurenge", "Gurenge -TV version-")]
    [InlineData("Clair de lune", "Suite bergamasque, L. 75: III. Clair de lune")]
    [InlineData("Clair de lune", "베르가마스크 모음곡, CD 82 : Debussy: Clair de lune, CD 82 No. 3")]
    [InlineData("Anti-Hero", "Anti-Hero")]
    [InlineData("Beyonce", "Beyoncé")]
    public void Title_SameSong_Matches(string query, string candidate)
        => Assert.True(Relevance.TitleMatches(query, candidate), $"{Relevance.TitleScore(query, candidate):0.00}");

    [Theory]
    [InlineData("Difficult", "Lost in It")]
    [InlineData("Difficult", "Best")]
    [InlineData("Intro", "Outro")]
    [InlineData("Gurenge", "Guren")]
    [InlineData("Love Story", "Lover")]
    [InlineData("Bohemian Rhapsody", "Bohemian Rhapsody / Radio Ga Ga (Live at Wembley Stadium, 13th July 1985)")]
    public void Title_OtherSong_DoesNotMatch(string query, string candidate)
        => Assert.False(Relevance.TitleMatches(query, candidate), $"{Relevance.TitleScore(query, candidate):0.00}");

    [Theory]
    [InlineData("Lady Gaga, Bruno Mars", "Lady Gaga & Bruno Mars", "Die With A Smile")]
    [InlineData("Lil Nas X feat. Billy Ray Cyrus", "Lil Nas X", "Old Town Road")]
    [InlineData("Michael Buble", "Cher", "Home (with Michael Bublé)")]
    [InlineData("Justin Bieber", "Justin Bieber", "Peaches")]
    [InlineData("", "Anyone", "Yesterday")]
    public void Artist_CreditedArtist_Matches(string query, string artist, string title)
        => Assert.True(Relevance.ArtistMatches(query, artist, title));

    [Theory]
    [InlineData("The xx", "The Ex")]
    [InlineData("Queen", "Killer Queen")]
    [InlineData("Gracie Abrams", "Piano Dreamers")]
    [InlineData("Taylor Swift", "Dallas String Quartet")]
    public void Artist_OtherArtist_DoesNotMatch(string query, string artist)
        => Assert.False(Relevance.ArtistMatches(query, artist, "Song"), $"{Relevance.ArtistScore(query, artist, "Song"):0.00}");

    [Fact]
    public void IsMatch_TheFilesIsrc_KeepsAResultInAnotherScript()
    {
        var q = new MetadataQuery { Title = "紅蓮華", Artist = "LiSA", Isrc = "JPU901900905" };
        Assert.True(Relevance.IsMatch(q, new MetadataCandidate { Title = "Gurenge", Artist = "LiSA", Isrc = "JPU901900905" }));
        Assert.False(Relevance.IsMatch(q, new MetadataCandidate { Title = "Gurenge", Artist = "LiSA" }));
    }

    // ── Another script (lead review 11-30: a Korean or Persian file must not end with nothing) ──

    private static MetadataQuery Native(string title, string artist, int seconds, int track = 1)
        => new() { Title = title, Artist = artist, Duration = TimeSpan.FromSeconds(seconds), TrackNumber = track };

    private static MetadataCandidate Latin(string title, string artist, int seconds, int? track = null)
        => new() { Title = title, Artist = artist, Duration = TimeSpan.FromSeconds(seconds), TrackNumber = track };

    [Theory]
    [InlineData("밤편지", "아이유", "Through the Night", "IU")]                       // Korean
    [InlineData("تملي معاك", "عمرو دياب", "Tamally Maak", "Amr Diab")]              // Arabic
    [InlineData("گل سنگم", "گوگوش", "Gole Sangam", "Googoosh")]                      // Persian
    [InlineData("紅蓮華", "LiSA", "Gurenge", "LiSA")]                                  // Japanese title only
    [InlineData("Кукла колдуна", "Король и Шут", "Kukla Kolduna", "Korol i Shut")]   // Cyrillic
    public void AnotherScript_IsListedOnTheFilesLength_CappedAndMarked(string title, string artist, string cTitle, string cArtist)
    {
        var q = Native(title, artist, 253);
        Assert.Equal(Relevance.Kind.AcrossScripts, Relevance.Classify(q, Latin(cTitle, cArtist, 253, 1)));
        Assert.Equal(Relevance.Kind.AcrossScripts, Relevance.Classify(q, Latin(cTitle, cArtist, 254)));
        // Another length: another recording (or another song).
        Assert.Equal(Relevance.Kind.None, Relevance.Classify(q, Latin(cTitle, cArtist, 256, 1)));
        // No length on either side: nothing to go on.
        Assert.Equal(Relevance.Kind.None, Relevance.Classify(q with { Duration = null }, Latin(cTitle, cArtist, 253, 1)));

        var marked = Relevance.MarkAcrossScripts(Latin(cTitle, cArtist, 253) with { Confidence = 0.97 });
        Assert.True(marked.MatchedAcrossScripts);
        Assert.True(marked.Confidence <= Relevance.CrossScriptCap);
    }

    [Fact]
    public void AnotherScript_TheComparableFieldMustStillMatch()
    {
        // Japanese title, Latin artist: the artist is compared as usual.
        var q = Native("紅蓮華", "LiSA", 236);
        Assert.Equal(Relevance.Kind.None, Relevance.Classify(q, Latin("Gurenge", "Aimer", 236)));
        // Cyrillic title compared as usual; the artist only in Latin letters.
        var ru = Native("Кукла колдуна", "Король и Шут", 204);
        Assert.Equal(Relevance.Kind.None, Relevance.Classify(ru, Latin("Дурак и молния", "Korol i Shut", 204)));
        Assert.Equal(Relevance.Kind.AcrossScripts, Relevance.Classify(ru, Latin("Кукла колдуна", "Korol i Shut", 204)));
    }

    [Fact]
    public void AnotherScript_NeitherNameComparable_TheTrackPositionMustAgree()
    {
        // Bench: "Aamel Eih" sits on the same Amr Diab album 0.3 s from "تملي معاك" (track 2).
        var q = Native("تملي معاك", "عمرو دياب", 271, track: 2);
        Assert.Equal(Relevance.Kind.None, Relevance.Classify(q, Latin("Aamel Eih", "Amr Diab", 271, 6)));
        Assert.Equal(Relevance.Kind.AcrossScripts, Relevance.Classify(q, Latin("Tamally Maak", "Amr Diab", 271, 2)));
    }

    [Fact]
    public void AnotherScript_OnlyARomanizationStandsIn_NotTheOtherWayRound()
    {
        // Bench: a Latin "LiSA" against Japanese-named artists listed only covers and karaoke.
        var q = Native("紅蓮華", "LiSA", 236);
        Assert.Equal(Relevance.Kind.None, Relevance.Classify(q, new MetadataCandidate
        {
            Title = "紅蓮華 (Cover)", Artist = "タカオカミズキ & 結月ゆかり", Duration = TimeSpan.FromSeconds(236),
        }));
    }

    [Fact]
    public async Task Bench_KoreanFile_IsOfferedThroughTheNightByIu_RankedAndScoredAsCrossScript()
    {
        var q = new MetadataQuery
        {
            Title = "밤편지", Artist = "아이유", Album = "밤편지", AlbumArtist = "아이유",
            Duration = TimeSpan.FromSeconds(253), TrackNumber = 1, TrackCount = 1, Year = 2017,
        };
        var result = await ReplayEngine().SearchAsync(q, TestContext.Current.CancellationToken);

        var top = Assert.Single(result.Candidates);
        Assert.Equal(("Through the Night", "IU", "Through the Night - Single"), (top.Title, top.Artist, top.Album));
        Assert.True(top.MatchedAcrossScripts);
        Assert.True(top.Confidence <= Relevance.CrossScriptCap);
    }

    [Fact]
    public void IsMatch_AlbumScope_NeedsTheAlbumAndItsArtist()
    {
        var q = new MetadataQuery { Album = "Discovery", AlbumArtist = "Daft Punk", AlbumScope = true };
        Assert.True(Relevance.IsMatch(q, new MetadataCandidate { Album = "Discovery (Deluxe)", AlbumArtist = "Daft Punk" }));
        Assert.False(Relevance.IsMatch(q, new MetadataCandidate { Album = "Homework", AlbumArtist = "Daft Punk" }));
        Assert.False(Relevance.IsMatch(q, new MetadataCandidate { Album = "Discovery", AlbumArtist = "Wilco" }));
    }

    [Fact]
    public void LookAlikes_OneRowPerWhatTheRowShows_TheCleanEditionStays()
    {
        var a = new MetadataCandidate { Provider = "Deezer", ProviderId = "1", Title = "Difficult", Artist = "Gracie Abrams", Album = "Good Riddance (Deluxe)", Year = 2023 };
        var b = a with { ProviderId = "2" };
        var clean = a with { Provider = "Apple Music", ProviderId = "3", ExplicitEdition = false };
        var kept = Relevance.WithoutLookAlikes(new[] { a, b, clean }, albumScope: false).ToList();
        Assert.Equal(new[] { "1", "3" }, kept.Select(c => c.ProviderId));
    }

    // ── MusicBrainz load shedding, provider status ──

    private sealed class SheddingHandler(int refusals) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (Calls <= refusals)
            {
                var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(busy);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"recordings":[]}""") });
        }
    }

    [Fact]
    public async Task ProviderHttp_RidesOutARunOfThree503s_AsMeasuredOnMusicBrainz()
    {
        // Measured 11-30: 16 of 40 MusicBrainz searches answered 503 (zone "search"/"global"),
        // up to three in a row. One retry made about one search in five "offline".
        var handler = new SheddingHandler(3);
        var http = new ProviderHttp(new HttpClient(handler), new RequestPacer(TimeSpan.Zero), retries: ProviderHttp.MusicBrainzRetries);
        Assert.Equal("""{"recordings":[]}""", await http.GetStringAsync("https://musicbrainz.org/ws/2/recording?query=x", TestContext.Current.CancellationToken));
        Assert.Equal(4, handler.Calls);

        var once = new ProviderHttp(new HttpClient(new SheddingHandler(3)), new RequestPacer(TimeSpan.Zero));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => once.GetStringAsync("https://musicbrainz.org/ws/2/recording?query=x", TestContext.Current.CancellationToken));
        Assert.Equal(ProviderOutcome.Busy, MetadataSearchService.Classify(ex));
    }

    [Fact]
    public void Classify_NamesBusy_Offline_AndOtherFailures()
    {
        Assert.Equal(ProviderOutcome.Busy, MetadataSearchService.Classify(new HttpRequestException("x", null, HttpStatusCode.TooManyRequests)));
        Assert.Equal(ProviderOutcome.Offline, MetadataSearchService.Classify(new HttpRequestException(HttpRequestError.NameResolutionError, "x")));
        Assert.Equal(ProviderOutcome.Failed, MetadataSearchService.Classify(new HttpRequestException("x", null, HttpStatusCode.InternalServerError)));
    }

    // ── A burst waits its turn (lead review 11-30) ──

    private sealed class PacedProvider(HttpClient http, RequestPacer pacer, TimeSpan timeout) : IMetadataProvider
    {
        private readonly ProviderHttp _http = new(http, pacer);
        public string Name => "Paced";
        public TimeSpan Timeout => timeout;
        public bool IsEnabled(AppSettings settings) => true;
        public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataQuery query, CancellationToken ct)
        {
            await _http.GetStringAsync("https://example.test/search?q=" + Uri.EscapeDataString(query.Title), ct);
            return new[] { new MetadataCandidate { Provider = Name, ProviderId = query.Title, Title = query.Title } };
        }
    }

    [Fact]
    public async Task Search_ABurstWaitsForItsPacingTurn_InsteadOfTimingOut()
    {
        // Apple's pacer allows ~20 requests a minute; its 12 s budget used to run while a
        // search queued for a slot, so a burst ended "Apple Music timed out".
        var pacer = new RequestPacer(TimeSpan.Zero, 1, TimeSpan.FromSeconds(1.5));
        var svc = new MetadataSearchService(new HttpClient(new SheddingHandler(0)), () => new AppSettings(),
            new IMetadataProvider[] { new PacedProvider(new HttpClient(new SheddingHandler(0)), pacer, TimeSpan.FromMilliseconds(500)) });

        var first = await svc.SearchAsync(new MetadataQuery { Title = "One" }, TestContext.Current.CancellationToken);
        var second = await svc.SearchAsync(new MetadataQuery { Title = "Two" }, TestContext.Current.CancellationToken);

        Assert.Equal(ProviderOutcome.Ok, first.Providers[0].Outcome);
        Assert.Equal(ProviderOutcome.Ok, second.Providers[0].Outcome);
        Assert.Equal("Two", Assert.Single(second.Candidates).Title);
    }

    [Fact]
    public async Task Search_TheBudgetStillEndsASlowAnswer()
    {
        var slow = new GatedProvider("Slow", Task.Delay(Timeout.Infinite, TestContext.Current.CancellationToken));
        var svc = new MetadataSearchService(new HttpClient(new SheddingHandler(0)), () => new AppSettings(),
            new IMetadataProvider[] { new TimedGate(slow, TimeSpan.FromMilliseconds(200)) });
        var result = await svc.SearchAsync(new MetadataQuery { Title = "One" }, TestContext.Current.CancellationToken);
        Assert.Equal(ProviderOutcome.TimedOut, result.Providers[0].Outcome);
    }

    private sealed class TimedGate(IMetadataProvider inner, TimeSpan timeout) : IMetadataProvider
    {
        public string Name => inner.Name;
        public TimeSpan Timeout => timeout;
        public bool IsEnabled(AppSettings settings) => true;
        public Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataQuery query, CancellationToken ct) => inner.SearchAsync(query, ct);
    }

    [Fact]
    public async Task IdentifierLookups_RunOnlyWhenTheFileCarriesTheIdentifier()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "MetadataSearchBench");
        var handler = new MetadataSearchBenchTests.FixtureHandler(dir, dir, MetadataSearchBenchTests.FixtureMode.Replay);
        var http = new HttpClient(handler);
        var fast = new RequestPacer(TimeSpan.Zero);
        var svc = new MetadataSearchService(http, () => new AppSettings(), new IMetadataProvider[]
        {
            new DeezerProvider(http, null, fast), new AppleMusicProvider(http, null, fast), new MusicBrainzProvider(http, null, fast),
        });
        await svc.SearchAsync(Difficult with { Barcode = "" }, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(handler.Used, u => u.Contains("upc", StringComparison.OrdinalIgnoreCase) || u.Contains("barcode", StringComparison.OrdinalIgnoreCase)
                                                 || u.Contains("isrc", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(handler.Missing.Where(u => u.Contains("upc") || u.Contains("barcode") || u.Contains("isrc")));
    }

    // ── Results as each source answers ──

    private sealed class GatedProvider(string name, Task gate, params MetadataCandidate[] hits) : IMetadataProvider
    {
        public string Name => name;
        public TimeSpan Timeout => TimeSpan.FromSeconds(30);
        public bool IsEnabled(AppSettings settings) => true;
        public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataQuery query, CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            return hits;
        }
    }

    private sealed class Collect : IProgress<MetadataSearchResult>
    {
        public readonly List<MetadataSearchResult> Reports = new();
        public void Report(MetadataSearchResult value) { lock (Reports) Reports.Add(value); }
    }

    [Fact]
    public async Task Search_ReportsEachSourcesResults_WhileTheSlowOneIsStillOut()
    {
        var slow = new TaskCompletionSource();
        var svc = new MetadataSearchService(new HttpClient(new SheddingHandler(0)), () => new AppSettings(), new IMetadataProvider[]
        {
            new GatedProvider("Fast", Task.CompletedTask, new MetadataCandidate { Provider = "Fast", ProviderId = "1", Title = "Difficult", Artist = "Gracie Abrams" }),
            new GatedProvider("Slow", slow.Task, new MetadataCandidate { Provider = "Slow", ProviderId = "2", Title = "Difficult (Live)", Artist = "Gracie Abrams" }),
        });
        IMetadataSearchService service = svc;
        var progress = new Collect();
        var search = service.SearchAsync(new MetadataQuery { Title = "Difficult", Artist = "Gracie Abrams" }, progress, TestContext.Current.CancellationToken);

        for (var i = 0; i < 200 && progress.Reports.Count == 0; i++) await Task.Delay(5, TestContext.Current.CancellationToken);
        var partial = Assert.Single(progress.Reports);
        Assert.Equal("1", Assert.Single(partial.Candidates).ProviderId);
        Assert.Equal(ProviderOutcome.Pending, partial.Providers.Single(p => p.Provider == "Slow").Outcome);
        Assert.False(search.IsCompleted);

        slow.SetResult();
        var final = await search;
        Assert.Equal(2, final.Candidates.Count);
        Assert.All(final.Providers, p => Assert.Equal(ProviderOutcome.Ok, p.Outcome));
        Assert.Single(progress.Reports); // the final result is the return value, not a report
    }
}
