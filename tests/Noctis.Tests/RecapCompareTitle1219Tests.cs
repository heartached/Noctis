using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 story fix: the comparison slide's title was "More than Jan 1 – Dec 19, 2025", two lines
/// of a date range. The title is a short fixed phrase now; the range moved to the small line
/// under it.
/// </summary>
[Collection("Localization")]
public class RecapCompareTitle1219Tests
{
    private static readonly DateTime Now = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Local);

    private static (List<PlayHistoryEvent> Log, Dictionary<Guid, Track> ById) Listening(int playsIn2025, int playsIn2026)
    {
        var tracks = Enumerable.Range(0, 4).Select(i => new Track
        {
            Id = Guid.NewGuid(), Title = $"Song {i}", Artist = $"Artist {i}", Album = $"Album {i}", AlbumId = Guid.NewGuid(),
            Duration = TimeSpan.FromMinutes(3), FilePath = $"C:/m/{i}.flac", Codec = "Flac Audio",
        }).ToList();
        var log = new List<PlayHistoryEvent>();
        void Add(int count, DateTime day)
        {
            for (var i = 0; i < count; i++)
            {
                var t = tracks[i % tracks.Count];
                log.Add(new PlayHistoryEvent
                {
                    Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = t.Artist,
                    PlayedAtUtc = day.AddMinutes(4 * i).ToUniversalTime(),
                });
            }
        }
        Add(playsIn2025, new DateTime(2025, 1, 1, 0, 30, 0));
        Add(playsIn2026, new DateTime(2026, 2, 1, 12, 0, 0));
        return (log, tracks.ToDictionary(t => t.Id));
    }

    [Theory]
    [InlineData(12, 30, "Recap.MoreThanLastTime")]
    [InlineData(30, 12, "Recap.LessThanLastTime")]
    [InlineData(20, 20, "Recap.AboutTheSame")]
    public void CompareTitle_IsAShortPhrase_AndTheRangeIsTheLineUnderIt(int before, int now, string key)
    {
        Loc.Instance.SetCulture("en");
        try
        {
            var (log, byId) = Listening(before, now);
            var period = new WrapPeriod(WrapPeriodKind.Year, new DateTime(2026, 1, 1));
            var story = RecapStoryBuilder.Build(log, byId, period, Now);
            Assert.Contains(story.Slides, s => s.Kind == RecapSlideKind.Compare);
            var texts = new RecapTexts(story);

            Assert.Equal(Loc.T(key), texts.CompareTitle);
            Assert.DoesNotMatch(@"\d", texts.CompareTitle);
            Assert.True(texts.CompareTitle.Length <= 20, texts.CompareTitle);
            // The compared range ("Jan 1 – Dec 19, 2025") is the small line under the title.
            Assert.Equal(Loc.T("Recap.ComparedWith", texts.ComparePrev), texts.CompareSub);
            Assert.Contains("2025", texts.CompareSub);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
        }
    }
}

/// <summary>
/// 12-19 story fix (the lead, live): "Time listened" with 39 minutes showed "39 minutes" over a
/// chip "1 hour". The hours chip shows from a whole hour up and never rounds up (DurationText's
/// rule on the Statistics page: whole hours, the minutes cut).
/// </summary>
[Collection("Localization")]
public class RecapHoursChip1219Tests
{
    [Theory]
    [InlineData(39, null)]
    [InlineData(59, null)]
    [InlineData(60, 1L)]
    [InlineData(89, 1L)]
    [InlineData(756, 12L)]
    public void TimeListened_HoursChip_FromAWholeHourUp_NeverRoundedUp(int minutes, long? hours)
    {
        Loc.Instance.SetCulture("en");
        try
        {
            // Ten plays of three songs, each heard whole, adding up to exactly this many minutes.
            var each = TimeSpan.FromMinutes(minutes / 10.0);
            var tracks = Enumerable.Range(0, 3).Select(i => new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = $"Artist {i}", Album = $"Album {i}", AlbumId = Guid.NewGuid(),
                Duration = each, FilePath = $"C:/m/{i}.flac", Codec = "Flac Audio",
            }).ToList();
            var log = new List<PlayHistoryEvent>();
            var at = new DateTime(2026, 3, 1, 8, 0, 0);
            for (var i = 0; i < 10; i++)
            {
                var t = tracks[i % 3];
                log.Add(new PlayHistoryEvent { Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = t.Artist, PlayedAtUtc = at.ToUniversalTime() });
                at = at + each + TimeSpan.FromMinutes(1);
            }
            var story = RecapStoryBuilder.Build(log, tracks.ToDictionary(t => t.Id),
                new WrapPeriod(WrapPeriodKind.Year, new DateTime(2026, 1, 1)), new DateTime(2026, 12, 19, 20, 0, 0));
            Assert.True(story.IsEnough);
            Assert.Equal(minutes, story.Stats.TotalMinutes);
            var chips = new RecapTexts(story).MinuteChips;
            var hourChips = chips.Where(c => c.Contains("hour")).ToList();
            if (hours is { } h) Assert.Equal(new[] { Loc.Plural("Recap.Hours", h) }, hourChips);
            else Assert.Empty(hourChips);
        }
        finally { Loc.Instance.SetCulture("en"); }
    }
}
