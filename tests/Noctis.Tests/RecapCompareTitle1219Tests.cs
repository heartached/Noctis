using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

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
