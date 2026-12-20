namespace Noctis.Services;

/// <summary>
/// When Home's yearly story card may show (owner 12-19, hint V1). The season runs from December 1
/// to January 31, local time, for the year that December belongs to: in December the story is the
/// year so far (January 1 to today), in January last year's, now complete. Later hides the card
/// for <see cref="LaterDays"/> days; Play and the x end it for the season (the stored season
/// year); the switch turns it off for good. Pure: the clock is injected, so every date is a test.
/// </summary>
public sealed class RecapSeason
{
    /// <summary>How long Later hides the card.</summary>
    public const int LaterDays = 7;

    private readonly Func<DateTime> _now;

    public RecapSeason(Func<DateTime> now) => _now = now;

    /// <summary>The local time the rule reads.</summary>
    public DateTime Now => _now();

    /// <summary>The story year the card offers on <paramref name="local"/>: December, that year;
    /// January, the year before; any other month, none.</summary>
    public static int? YearOf(DateTime local) => local.Month switch
    {
        12 => local.Year,
        1 => local.Year - 1,
        _ => null,
    };

    /// <summary>
    /// The year "{year} Wrapped" offers on <paramref name="local"/> (owner 12-20), for every way in
    /// (Settings, Statistics, the Wrap, Home): in December the year so far; from January to
    /// November the year before, complete, unless it had too little listening for a story
    /// (<paramref name="hasEnough"/>, asked only then), and then this year. So the name turns to
    /// the new year by itself on December 1.
    /// </summary>
    public static int StoryYear(DateTime local, Func<int, bool> hasEnough) =>
        local.Month == 12 || !hasEnough(local.Year - 1) ? local.Year : local.Year - 1;

    /// <summary>Enough listening for a story: the story builder's own rule.</summary>
    public static bool IsEnough(WrapStats stats) =>
        stats.TotalPlays >= RecapStoryBuilder.MinimumPlays && stats.UniqueTracks >= RecapStoryBuilder.MinimumSongs;

    /// <summary>The year in season now, or null.</summary>
    public int? Year => YearOf(_now());

    /// <summary>December: the story is the year so far.</summary>
    public bool IsSoFar => _now().Month == 12;

    /// <summary>The story's period for <paramref name="year"/>.</summary>
    public static WrapPeriod PeriodOf(int year) => new(WrapPeriodKind.Year, new DateTime(year, 1, 1));

    /// <summary>
    /// Whether the card may show now, before any listening is looked at: in season, the switch
    /// on, not played or put away with the x this season (<paramref name="doneYear"/> is the last
    /// season ended; an earlier season after the clock was set back counts as ended too), and not
    /// put off with Later. A Later that ends more than <see cref="LaterDays"/> days (and a day's
    /// slack, for a clock nudged back) from now was set under a later clock (the PC's clock went
    /// back): it no longer holds.
    /// </summary>
    public bool MayShow(bool enabled, int doneYear, DateTime? laterUntil)
    {
        var now = _now();
        if (!enabled || YearOf(now) is not int year) return false;
        if (year <= doneYear) return false;
        if (laterUntil is { } until && now < until && until - now <= TimeSpan.FromDays(LaterDays + 1)) return false;
        return true;
    }

    /// <summary>When a Later pressed now ends.</summary>
    public DateTime LaterUntil() => _now().AddDays(LaterDays);
}
