using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>Home's yearly story card: when it may show (owner 12-19, hint V1). Pure date cases.</summary>
public class RecapSeason1219Tests
{
    private static RecapSeason At(int y, int m, int d, int h = 12, int min = 0) => new(() => new DateTime(y, m, d, h, min, 0));

    [Theory]
    [InlineData(2026, 11, 30, 23, 59, null)]
    [InlineData(2026, 12, 1, 0, 0, 2026)]
    [InlineData(2026, 12, 31, 23, 59, 2026)]
    [InlineData(2027, 1, 1, 0, 0, 2026)]
    [InlineData(2027, 1, 31, 23, 59, 2026)]
    [InlineData(2027, 2, 1, 0, 0, null)]
    [InlineData(2028, 2, 29, 12, 0, null)]   // leap day: out of season
    [InlineData(2028, 1, 31, 12, 0, 2027)]   // a leap year's January: last year's story
    [InlineData(2028, 12, 1, 0, 0, 2028)]
    [InlineData(2026, 6, 15, 12, 0, null)]
    public void Season_IsDecemberAndJanuary_ForTheYearThatDecemberBelongsTo(int y, int m, int d, int h, int min, int? year)
    {
        var season = At(y, m, d, h, min);
        Assert.Equal(year, season.Year);
        Assert.Equal(year != null, season.MayShow(enabled: true, doneYear: 0, laterUntil: null));
        Assert.Equal(m == 12, season.IsSoFar);
    }

    [Fact]
    public void December_IsTheYearSoFar_January_TheWholeYearBefore()
    {
        Assert.True(At(2026, 12, 19).IsSoFar);
        Assert.False(At(2027, 1, 5).IsSoFar);
        Assert.Equal(new WrapPeriod(WrapPeriodKind.Year, new DateTime(2026, 1, 1)), RecapSeason.PeriodOf(At(2027, 1, 5).Year!.Value));
    }

    [Fact]
    public void Switch_Off_NeverShows()
    {
        Assert.False(At(2026, 12, 5).MayShow(enabled: false, doneYear: 0, laterUntil: null));
    }

    [Fact]
    public void PlayOrX_EndsTheSeason_UntilNextDecember()
    {
        // Ended in December 2026: not in the rest of December, not in January, again in December 2027.
        Assert.False(At(2026, 12, 20).MayShow(true, 2026, null));
        Assert.False(At(2027, 1, 20).MayShow(true, 2026, null));
        Assert.True(At(2027, 12, 1, 0, 0).MayShow(true, 2026, null));
        // Ended in January (last year's season): next December shows the new year's.
        Assert.True(At(2027, 12, 2).MayShow(true, 2026, null));
    }

    [Fact]
    public void Later_HidesForSevenDays_ThenComesBack_IfStillInSeason()
    {
        var pressed = At(2026, 12, 10, 9, 0);
        var until = pressed.LaterUntil();
        Assert.Equal(new DateTime(2026, 12, 17, 9, 0, 0), until);
        Assert.False(At(2026, 12, 10, 9, 1).MayShow(true, 0, until));
        Assert.False(At(2026, 12, 17, 8, 59).MayShow(true, 0, until));
        Assert.True(At(2026, 12, 17, 9, 0).MayShow(true, 0, until));
        // Pressed on Jan 28: the week ends after the season does.
        var late = At(2027, 1, 28).LaterUntil();
        Assert.False(At(2027, 1, 31, 23, 0).MayShow(true, 0, late));
        Assert.False(At(2027, 2, 4, 13, 0).MayShow(true, 0, late));
        Assert.True(At(2027, 12, 1, 0, 0).MayShow(true, 0, late));
    }

    [Fact]
    public void PcClockSetBack_DoesNotBringBackAnEndedSeason_NorKeepAStaleLater()
    {
        // The x in December 2026, then the clock set back to December 2025: still ended.
        Assert.False(At(2025, 12, 15).MayShow(true, 2026, null));
        // Later pressed on Dec 20 2026, the clock then set back a month and a half: the Later
        // ends more than a week ahead, it was set under a later clock and no longer holds.
        var until = At(2026, 12, 20).LaterUntil();
        Assert.True(At(2026, 12, 1, 8, 0).MayShow(true, 0, until));
        // Set back by an hour right after Later: still hidden (a day's slack).
        Assert.False(At(2026, 12, 20, 11, 0).MayShow(true, 0, until));
    }
}
