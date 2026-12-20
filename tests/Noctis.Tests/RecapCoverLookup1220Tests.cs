using System.Text;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-20, "make sure the artworks show": in his history the year's first song and its two
/// most played songs are of an artist he removed from the library, so the story had no cover for
/// them. <see cref="RecapCoverLookup"/> finds such a song's cover by artist and title (Apple's
/// song search, faked here) and keeps it on disk; the builder asks it only for songs it shows.
/// </summary>
public class RecapCoverLookup1220Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-recapcovers-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static readonly byte[] Jpeg = Enumerable.Repeat((byte)0x11, 600).Select((b, i) => i == 0 ? (byte)0xFF : i == 1 ? (byte)0xD8 : b).ToArray();

    private static string Answer(params (string Track, string Artist, string Art)[] rows) =>
        "{\"resultCount\":" + rows.Length + ",\"results\":[" + string.Join(",", rows.Select(r =>
            $"{{\"wrapperType\":\"track\",\"trackName\":{Q(r.Track)},\"artistName\":{Q(r.Artist)},\"artworkUrl100\":{Q(r.Art)}}}")) + "]}";

    private static string Q(string s) => System.Text.Json.JsonSerializer.Serialize(s);

    private const string Art = "https://is1-ssl.mzstatic.com/image/thumb/Music115/v4/aa/bb/cc/x.rgb.jpg/100x100bb.jpg";

    [Fact]
    public void Pick_TakesTheSameSongByTheSameArtist_AtTheWantedSize()
    {
        var json = Answer(
            ("Angels (Live)", "Someone Else", "https://is1-ssl.mzstatic.com/a/100x100bb.jpg"),
            ("ANGELS", "Other Band", "https://is1-ssl.mzstatic.com/b/100x100bb.jpg"),
            ("Angels", "Chase Atlantic", Art));
        var url = RecapCoverLookup.PickArtworkUrl(json, "Chase Atlantic", "ANGELS");
        Assert.Equal("https://is1-ssl.mzstatic.com/image/thumb/Music115/v4/aa/bb/cc/x.rgb.jpg/600x600bb.jpg", url);
    }

    [Fact]
    public void Pick_ReadsATitleWithGuests_AndAnArtistCreditWithGuests()
    {
        // The play says "404vincent & Rozei" / "Bad and Dangerous (feat. Rozei)"; Apple files it
        // under the first artist with the guest in the title.
        var json = Answer(("Bad and Dangerous (feat. Rozei)", "404vincent", Art));
        Assert.NotNull(RecapCoverLookup.PickArtworkUrl(json, "404vincent & Rozei", "Bad and Dangerous (feat. Rozei)"));
        Assert.Contains("404vincent%20Bad%20and%20Dangerous", RecapCoverLookup.SearchUrl("404vincent & Rozei", "Bad and Dangerous (feat. Rozei)"));
    }

    [Fact]
    public void Pick_RefusesAnotherSong_AnotherArtist_AndAForeignHost()
    {
        Assert.Null(RecapCoverLookup.PickArtworkUrl(Answer(("Angel", "Chase Atlantic", Art)), "Chase Atlantic", "ANGELS"));
        Assert.Null(RecapCoverLookup.PickArtworkUrl(Answer(("ANGELS", "Robbie Williams", Art)), "Chase Atlantic", "ANGELS"));
        Assert.Null(RecapCoverLookup.PickArtworkUrl(Answer(("ANGELS", "Chase Atlantic", "https://example.com/100x100bb.jpg")), "Chase Atlantic", "ANGELS"));
        Assert.Null(RecapCoverLookup.PickArtworkUrl(Answer(("ANGELS", "Chase Atlantic", "http://is1-ssl.mzstatic.com/x/100x100bb.jpg")), "Chase Atlantic", "ANGELS"));
        Assert.Null(RecapCoverLookup.PickArtworkUrl("not json", "Chase Atlantic", "ANGELS"));
        Assert.Null(RecapCoverLookup.PickArtworkUrl("{\"results\":[]}", "Chase Atlantic", "ANGELS"));
    }

    [Fact]
    public async Task AMissedSong_IsFetchedOnce_SavedOnDisk_AndFoundWithoutTheNetworkNextTime()
    {
        var asked = new List<string>();
        Task<byte[]?> Get(string url, long max, CancellationToken ct)
        {
            lock (asked) asked.Add(url);
            return Task.FromResult<byte[]?>(url.Contains("/search")
                ? Encoding.UTF8.GetBytes(Answer(("ANGELS", "Chase Atlantic", Art)))
                : Jpeg);
        }
        var lookup = new RecapCoverLookup(_dir, Get);

        Assert.Null(lookup.Cached("Chase Atlantic", "ANGELS"));
        Assert.Null(lookup.Cached("Chase Atlantic", "ANGELS")); // asked twice, fetched once
        Assert.Equal(1, lookup.MissingCount);
        Assert.Empty(asked); // Cached never goes to the network

        Assert.Equal(1, await lookup.FetchMissingAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, asked.Count);
        Assert.Contains("600x600bb.jpg", asked[1]);

        var path = lookup.Cached("Chase Atlantic", "ANGELS");
        Assert.NotNull(path);
        Assert.Equal(Jpeg, File.ReadAllBytes(path!));
        Assert.Equal(0, lookup.MissingCount);

        // Another story (another lookup object) reads the disk.
        var again = new RecapCoverLookup(_dir, (_, _, _) => throw new InvalidOperationException("no network wanted"));
        Assert.Equal(path, again.Cached("chase atlantic", " angels "));
        Assert.Equal(0, await again.FetchMissingAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ASongAppleDoesNotHave_IsNotAskedAgainForAWeek_ButNoAnswerIsNotAMiss()
    {
        var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var searches = 0;
        byte[]? reply = Encoding.UTF8.GetBytes("{\"results\":[]}");
        Task<byte[]?> Get(string url, long max, CancellationToken ct)
        {
            Interlocked.Increment(ref searches);
            return Task.FromResult(reply);
        }
        var lookup = new RecapCoverLookup(_dir, Get, () => now);

        Assert.Null(lookup.Cached("bloom", "Not Enough"));
        Assert.Equal(0, await lookup.FetchMissingAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, searches);

        now = now.AddDays(6);
        Assert.Null(lookup.Cached("bloom", "Not Enough"));
        Assert.Equal(0, await lookup.FetchMissingAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, searches); // still within the week

        now = now.AddDays(2);
        Assert.Null(lookup.Cached("bloom", "Not Enough"));
        await lookup.FetchMissingAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, searches);

        // No answer at all (offline): asked again the next time, no week's wait.
        reply = null;
        Assert.Null(lookup.Cached("Nobody", "Offline Song"));
        await lookup.FetchMissingAsync(TimeSpan.FromSeconds(5));
        Assert.Null(lookup.Cached("Nobody", "Offline Song"));
        await lookup.FetchMissingAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, searches);
    }

    [Fact]
    public async Task ASlowNetwork_GivesUpAtTheBudget_AndNeverThrows()
    {
        async Task<byte[]?> Get(string url, long max, CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return null;
        }
        var lookup = new RecapCoverLookup(_dir, Get);
        Assert.Null(lookup.Cached("Chase Atlantic", "ANGELS"));
        var started = DateTime.UtcNow;
        Assert.Equal(0, await lookup.FetchMissingAsync(TimeSpan.FromMilliseconds(300)));
        Assert.InRange((DateTime.UtcNow - started).TotalSeconds, 0, 5);
        Assert.False(Directory.Exists(_dir) && Directory.EnumerateFiles(_dir).Any());
    }

    [Fact]
    public async Task ABodyThatIsNotAPicture_IsNotSaved()
    {
        Task<byte[]?> Get(string url, long max, CancellationToken ct) => Task.FromResult<byte[]?>(url.Contains("/search")
            ? Encoding.UTF8.GetBytes(Answer(("ANGELS", "Chase Atlantic", Art)))
            : Encoding.UTF8.GetBytes(new string('<', 600)));
        var lookup = new RecapCoverLookup(_dir, Get);
        lookup.Cached("Chase Atlantic", "ANGELS");
        Assert.Equal(0, await lookup.FetchMissingAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(lookup.Cached("Chase Atlantic", "ANGELS"));
    }

    // ── The builder: the songs it shows ask, the hundreds it only weighs do not ──

    private static readonly DateTime Now = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Local);
    private static readonly WrapPeriod Year2026 = new(WrapPeriodKind.Year, new DateTime(2026, 1, 1));

    private static PlayHistoryEvent Gone(string title, string artist, DateTime local) => new()
    {
        Id = Guid.NewGuid(), TrackId = Guid.NewGuid(), Title = title, Artist = artist, PlayedAtUtc = local.ToUniversalTime(),
    };

    private static PlayHistoryEvent Play(Track t, DateTime local) => new()
    {
        Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = t.Artist, PlayedAtUtc = local.ToUniversalTime(),
    };

    [Fact]
    public void Builder_GivesALostSongItsLookedUpCover_AndAsksOnlyForSongsItShows()
    {
        var ratito = new Track { Id = Guid.NewGuid(), Title = "Un Ratito", Artist = "Bad Bunny", Album = "Un Verano Sin Ti", AlbumId = Guid.NewGuid(),
            Genre = "Latin", Codec = "Flac Audio", FilePath = @"B:\FLAC\Un Ratito.flac", Duration = TimeSpan.FromMinutes(3),
            AlbumArtworkPath = @"C:\covers\ratito.jpg" };
        var byId = new[] { ratito }.ToDictionary(t => t.Id);
        var log = new List<PlayHistoryEvent> { Gone("Bad and Dangerous (feat. Rozei)", "404vincent & Rozei", new DateTime(2026, 1, 1, 10, 0, 0)) };
        var at = new DateTime(2026, 2, 1, 20, 0, 0);
        void Add(Func<DateTime, PlayHistoryEvent> make, int n) { for (var i = 0; i < n; i++) { log.Add(make(at)); at = at.AddMinutes(5); } }
        Add(t => Gone("ANGELS", "Chase Atlantic", t), 88);
        Add(t => Gone("INTRO", "Chase Atlantic", t), 87);
        Add(t => Play(ratito, t), 30);
        // Many lost songs played once: the story weighs them (which song can play?) but shows none.
        for (var i = 0; i < 300; i++) Add(t => Gone("Lost " + i, "Gone Artist " + i, t), 1);

        var asked = new List<(string Artist, string Title)>();
        string? Cover(string artist, string title)
        {
            asked.Add((artist, title));
            return title == "ANGELS" ? @"C:\cache\angels.jpg" : null;
        }
        var story = RecapStoryBuilder.Build(log, byId, Year2026, Now, songCover: Cover);

        Assert.Equal("ANGELS", story.Songs[0].Title);
        Assert.Equal(@"C:\cache\angels.jpg", story.Songs[0].ArtworkPath);
        Assert.Equal(@"C:\covers\ratito.jpg", story.Songs.First(s => s.Title == "Un Ratito").ArtworkPath); // the library's own, never asked
        Assert.Contains(("Chase Atlantic", "ANGELS"), asked);
        Assert.Contains(("404vincent & Rozei", "Bad and Dangerous (feat. Rozei)"), asked);
        Assert.DoesNotContain(asked, a => a.Title == "Un Ratito");
        // Only what the slides show: far fewer than the 300 lost songs of the period.
        Assert.InRange(asked.Select(a => a.Title).Distinct().Count(), 2, RecapCoverLookup.MaxLookups);
        // The #1 artist has no portrait and nothing in the library: their top song's cover stands in.
        Assert.Equal(@"C:\cache\angels.jpg", story.Artists[0].ArtworkPath);
    }
}
