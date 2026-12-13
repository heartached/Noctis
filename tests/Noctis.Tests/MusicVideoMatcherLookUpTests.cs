using Noctis.Models;
using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-13 b, the known bug "Take On Me still auto-matched a 360p re-upload in one live search".
/// Fifteen live searches (MusicVideoMatcherLiveProbe, five songs three times) all picked the
/// official upload: every result carried its channel, views and verified flag. A flat search
/// sometimes comes back without them (the "hello" fixture), and then the official upload
/// (djV11Xbc914, 2160 px) and the re-upload titled "Official Music video" (ZKspel3BEog, 314 px)
/// tie at 0.95 on title and length, and YouTube's order picks. The results that could still win
/// are now read from their own pages (channel, verified, views) before the pick. Fixture: the
/// live search of 12-13 (takeonme-1213), trimmed to the fields the parser reads.
/// </summary>
public class MusicVideoMatcherLookUpTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-mvlookup-" + Guid.NewGuid().ToString("N")[..8]);

    public MusicVideoMatcherLookUpTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static IReadOnlyList<YouTubeVideoInfo> Full() =>
        YtDlpParsing.ParseVideoInfos(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MusicVideoSearch", "takeonme-1213.jsonl")));

    /// <summary>The same search as a bare flat search returns it, the re-upload ranked first.</summary>
    private static List<YouTubeVideoInfo> BareReUploadFirst()
    {
        var bare = Full().Select(r => new YouTubeVideoInfo(r.Id, r.Title, null, r.DurationSeconds)).ToList();
        var reUpload = bare.Single(r => r.Id == "ZKspel3BEog");
        bare.Remove(reUpload);
        bare.Insert(0, reUpload);
        return bare;
    }

    [Fact]
    public void WithChannelData_TheOfficialUploadWins_InAnyOrder()
    {
        Assert.Equal("djV11Xbc914", MusicVideoMatcher.PickBest(Full(), "a-ha", "Take On Me", 225)?.Id);
        Assert.Equal("djV11Xbc914", MusicVideoMatcher.PickBest(Full().Reverse().ToList(), "a-ha", "Take On Me", 225)?.Id);
        Assert.Empty(MusicVideoMatcher.ToLookUp(Full(), "a-ha", "Take On Me", 225)); // nothing to look up
    }

    [Fact]
    public void Bare_TheScoresTie_SoTheOrderPicks_AndTheContendersAreLookedUp()
    {
        var bare = BareReUploadFirst();
        // The failure the look-ups exist for: without channel data the re-upload ranked first wins.
        Assert.Equal("ZKspel3BEog", MusicVideoMatcher.PickBest(bare, "a-ha", "Take On Me", 225)?.Id);
        var ids = MusicVideoMatcher.ToLookUp(bare, "a-ha", "Take On Me", 225).Select(r => r.Id).ToList();
        Assert.Contains("djV11Xbc914", ids);
        Assert.Contains("ZKspel3BEog", ids);
        Assert.True(ids.Count <= MusicVideoMatcher.MaxLookUps);
    }

    [Fact]
    public void OneClearWinner_IsNotLookedUp()
    {
        var one = new List<YouTubeVideoInfo>
        {
            new("djV11Xbc914", "a-ha - Take On Me (Official Video) [4K]", null, 244),
            new("kmDBDn8Ju6w", "a-ha - Take On Me (Lyrics)", null, 227),
        };
        Assert.Empty(MusicVideoMatcher.ToLookUp(one, "a-ha", "Take On Me", 225));
    }

    private sealed class BareSearchSource : IYouTubeVideoSource
    {
        public List<string> Lookups { get; } = new();
        public bool FailLookups { get; set; }
        public bool IsAvailable => true;

        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<YouTubeVideoInfo>>(BareReUploadFirst());

        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct)
        {
            var id = YouTubeLinks.TryGetVideoId(url)!;
            Lookups.Add(id);
            if (FailLookups) return Task.FromException<YouTubeVideoInfo?>(new InvalidOperationException("offline"));
            return Task.FromResult(Full().FirstOrDefault(r => r.Id == id));
        }

        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct)
            => Task.FromResult($"https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&id={videoId}");
    }

    private static Track TakeOnMe() => new()
    {
        Id = Guid.NewGuid(), Title = "Take On Me", Artist = "a-ha", Duration = TimeSpan.FromSeconds(225),
        FilePath = @"C:\Music\a-ha\Take On Me.flac",
    };

    [Fact]
    public async Task AutomaticMatch_FromABareSearch_LooksTheContendersUp_AndTakesTheOfficialUpload()
    {
        var source = new BareSearchSource();
        var service = new MusicVideoStreamService(source, new MusicVideoChoiceStore(Path.Combine(_dir, "choices.json")));
        var track = TakeOnMe();
        var stream = await service.FindForTrackAsync(track, autoFind: true, CancellationToken.None);
        Assert.Equal("djV11Xbc914", stream?.VideoId);
        Assert.Equal("djV11Xbc914", service.GetChoice(track)?.VideoId);
        Assert.Equal(MusicVideoMatcher.Version, service.GetChoice(track)?.MatcherVersion);
        Assert.InRange(source.Lookups.Count, 2, MusicVideoMatcher.MaxLookUps);
    }

    [Fact]
    public async Task FailedLookUps_KeepTheSearchsEntries()
    {
        var source = new BareSearchSource { FailLookups = true };
        var service = new MusicVideoStreamService(source, new MusicVideoChoiceStore(Path.Combine(_dir, "choices.json")));
        var stream = await service.FindForTrackAsync(TakeOnMe(), autoFind: true, CancellationToken.None);
        // As before the look-ups: the order decides. Nothing worse than that, and no throw.
        Assert.Equal("ZKspel3BEog", stream?.VideoId);
    }
}
