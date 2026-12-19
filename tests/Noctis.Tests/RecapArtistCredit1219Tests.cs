using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 story fix: the story's, the Wrap's and the Statistics page's top artists credit a play
/// to the same name the Artists page files its song under (the first artist of the credit, by
/// the Settings separators and kept-together names), so one person is never listed twice.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class RecapArtistCredit1219Tests
{
    private static readonly DateTime Now = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Local);
    private static readonly WrapPeriod Year2026 = new(WrapPeriodKind.Year, new DateTime(2026, 1, 1));

    private static Track T(string title, string artist) => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = artist, Album = title, AlbumId = Guid.NewGuid(),
        Duration = TimeSpan.FromMinutes(3), FilePath = "C:/m/" + title + ".flac", Codec = "Flac Audio",
    };

    /// <summary>Plays four minutes apart (each three-minute song heard whole), logged with
    /// <paramref name="loggedArtist"/> (the tag as it was when it played).</summary>
    private static void Plays(List<PlayHistoryEvent> log, Track t, int count, DateTime start, string? loggedArtist = null)
    {
        for (var i = 0; i < count; i++)
            log.Add(new PlayHistoryEvent
            {
                Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = loggedArtist ?? t.Artist,
                PlayedAtUtc = start.AddMinutes(4 * (log.Count)).ToUniversalTime(),
            });
    }

    private static (List<string> Wrap, List<string> Stats, List<string> Story) TopArtists(List<Track> tracks, List<PlayHistoryEvent> log)
    {
        log.Sort((a, b) => a.PlayedAtUtc.CompareTo(b.PlayedAtUtc));
        var byId = tracks.ToDictionary(t => t.Id);
        var wrap = WrapStatsBuilder.Build(log, byId, Year2026, Now).TopArtists.Select(a => a.Name).ToList();
        var stats = ListeningReportBuilder.Build(log, new PlayEventResolver(byId), ListeningPeriod.AllTime, Now)
            .TopArtists.Select(a => a.Name).ToList();
        var story = RecapStoryBuilder.Build(log, byId, Year2026, Now).Artists.Select(a => a.Name).ToList();
        return (wrap, stats, story);
    }

    /// <summary>
    /// The Wrap, the story and Statistics read the credit the play was LOGGED with, the Artists
    /// page the library's tag as it is now. A song retagged from "Juice WRLD &amp; Marshmello" to
    /// "Juice WRLD; Marshmello" (so the Artists page files it under Juice WRLD) kept its old plays
    /// under "Juice WRLD &amp; Marshmello": the same person twice in the top artists.
    /// </summary>
    [Fact]
    public void RetaggedCredit_CountsUnderTheArtistsPageName_InWrapStatisticsAndStory()
    {
        ArtistCredit.ResetToDefaults();
        var lucid = T("Lucid Dreams", "Juice WRLD");
        var comeAndGo = T("Come & Go", "Juice WRLD; Marshmello");
        var drake = T("One Dance", "Drake");
        var drake2 = T("Controlla", "Drake");
        var tracks = new List<Track> { lucid, comeAndGo, drake, drake2 };
        var log = new List<PlayHistoryEvent>();
        var start = new DateTime(2026, 3, 1, 12, 0, 0);
        Plays(log, lucid, 5, start);
        Plays(log, comeAndGo, 4, start, loggedArtist: "Juice WRLD & Marshmello");
        Plays(log, drake, 3, start);
        Plays(log, drake2, 3, start);

        Assert.Equal("Juice WRLD", comeAndGo.GroupingArtist); // the Artists page

        var (wrap, stats, story) = TopArtists(tracks, log);
        Assert.Equal(new[] { "Juice WRLD", "Drake" }, wrap);
        Assert.Equal(wrap, stats);
        Assert.Equal(wrap, story);

        var byId = tracks.ToDictionary(t => t.Id);
        var top = RecapStoryBuilder.Build(log, byId, Year2026, Now).Artists[0];
        Assert.Equal(9, top.Plays);
        Assert.Equal(27, top.Minutes, 3); // all nine plays heard whole
    }

    /// <summary>
    /// "A &amp; B" and a kept-together name: the three lists name exactly what the Artists page
    /// files the songs under, with the shipped separators ("&amp;" is not one: duos carry it in
    /// their name) and with "&amp;" added in Settings (then "A &amp; B" counts for A, and "Earth,
    /// Wind &amp; Fire" stays whole).
    /// </summary>
    [Fact]
    public void AmpersandCredits_And_KeptTogetherNames_AgreeWithTheArtistsPage()
    {
        try
        {
            foreach (var withAmpersand in new[] { false, true })
            {
                ArtistCredit.ResetToDefaults();
                if (withAmpersand)
                    ArtistCredit.Configure(ArtistGroupMode.Artist, ArtistCredit.DefaultSeparators.Append("&"));
                var a = T("Song A", "Juice WRLD");
                var ab = T("Song AB", "Juice WRLD & Marshmello");
                var ewf = T("September", "Earth, Wind & Fire");
                var tracks = new List<Track> { a, ab, ewf };
                var log = new List<PlayHistoryEvent>();
                var start = new DateTime(2026, 5, 1, 12, 0, 0);
                Plays(log, a, 6, start);
                Plays(log, ab, 3, start);
                Plays(log, ewf, 4, start);

                var page = tracks.Select(t => t.GroupingArtist).Distinct().OrderBy(n => n).ToList();
                var (wrap, stats, story) = TopArtists(tracks, log);
                Assert.Equal(page, wrap.OrderBy(n => n).ToList());
                Assert.Equal(wrap, stats);
                Assert.Equal(wrap, story);
                Assert.Contains("Earth, Wind & Fire", wrap);
                if (withAmpersand)
                {
                    Assert.DoesNotContain("Juice WRLD & Marshmello", wrap);
                    Assert.Equal("Juice WRLD", wrap[0]);
                }
                else
                {
                    Assert.Contains("Juice WRLD & Marshmello", wrap);
                }
            }
        }
        finally
        {
            ArtistCredit.ResetToDefaults();
        }
    }
}
