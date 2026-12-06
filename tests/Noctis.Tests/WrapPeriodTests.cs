using System.Globalization;
using System.Text.Json;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Wrap periods with history (Discord 12-05, Mapletic / Duckyvictus: "per week, month, quarter,
/// half, year, all time", "every month recorded"): the period maths, the recaps built for each
/// kind, which periods have plays, and the archive keeping a finished year's months, quarters
/// and halves.
/// </summary>
public class WrapPeriodTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"wrap_period_test_{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        if (File.Exists(_file)) File.Delete(_file);
    }

    private static DateTime Local(int y, int m, int d, int h = 12, int min = 0) => new(y, m, d, h, min, 0, DateTimeKind.Local);

    private static Track Song(string title = "Song", string artist = "Artist") => new()
    {
        Title = title, Artist = artist, Album = "Album", AlbumArtist = artist,
        AlbumId = Track.ComputeAlbumId(artist, "Album"), Genre = "Pop", Duration = TimeSpan.FromMinutes(4),
    };

    private static PlayHistoryEvent Play(Track t, DateTime local) => new()
    {
        TrackId = t.Id, Title = t.Title, Artist = t.Artist, PlayedAtUtc = local.ToUniversalTime(),
    };

    private static Dictionary<Guid, Track> Lib(params Track[] tracks) => tracks.ToDictionary(t => t.Id);

    // ── Period maths ──

    [Theory]
    [InlineData(DayOfWeek.Monday, 2026, 11, 30)]   // Thursday Dec 3 2026, weeks from Monday
    [InlineData(DayOfWeek.Sunday, 2026, 11, 29)]   // ... from Sunday
    [InlineData(DayOfWeek.Saturday, 2026, 11, 28)] // ... from Saturday (Arabic cultures)
    public void Week_StartsOnTheGivenFirstDay(DayOfWeek first, int y, int m, int d)
    {
        var week = WrapPeriod.Containing(WrapPeriodKind.Week, Local(2026, 12, 3, 23, 59), first);
        Assert.Equal(new DateTime(y, m, d), week.Start);
        Assert.Equal(week.Start.AddDays(7), week.End);
        Assert.Equal(first, week.Start.DayOfWeek);
    }

    [Fact]
    public void Week_Boundary_LastMinuteOfSundayAndFirstOfMonday()
    {
        var sunday = WrapPeriod.Containing(WrapPeriodKind.Week, Local(2026, 12, 6, 23, 59), DayOfWeek.Monday);
        var monday = WrapPeriod.Containing(WrapPeriodKind.Week, Local(2026, 12, 7, 0, 0), DayOfWeek.Monday);
        Assert.Equal(new DateTime(2026, 11, 30), sunday.Start);
        Assert.Equal(new DateTime(2026, 12, 7), monday.Start);
        Assert.Equal(monday, sunday.Next);
        Assert.Equal(sunday, monday.Previous);
        Assert.True(sunday.Contains(Local(2026, 12, 6, 23, 59)));
        Assert.False(sunday.Contains(Local(2026, 12, 7, 0, 0)));
    }

    /// <summary>2026 has an ISO week 53 (Dec 28 2026 - Jan 3 2027): one period across the new
    /// year, before week 1 of 2027.</summary>
    [Fact]
    public void Week53_SpansTheNewYear_AsOnePeriod()
    {
        var newYearsEve = WrapPeriod.Containing(WrapPeriodKind.Week, Local(2026, 12, 31), DayOfWeek.Monday);
        var second = WrapPeriod.Containing(WrapPeriodKind.Week, Local(2027, 1, 2), DayOfWeek.Monday);
        Assert.Equal(newYearsEve, second);
        Assert.Equal(new DateTime(2026, 12, 28), newYearsEve.Start);
        Assert.Equal(53, ISOWeek.GetWeekOfYear(newYearsEve.Start));
        Assert.Equal(new DateTime(2027, 1, 4), newYearsEve.Next.Start);
        Assert.Equal(1, ISOWeek.GetWeekOfYear(newYearsEve.Next.Start));
        Assert.Equal(new DateTime(2026, 12, 21), newYearsEve.Previous.Start);
        Assert.Equal("Dec 28, 2026 – Jan 3, 2027", newYearsEve.Label(CultureInfo.GetCultureInfo("en-US")));
    }

    [Theory]
    [InlineData(WrapPeriodKind.Month, 2027, 1, 2026, 12)]
    [InlineData(WrapPeriodKind.Quarter, 2027, 1, 2026, 10)]
    [InlineData(WrapPeriodKind.HalfYear, 2027, 1, 2026, 7)]
    [InlineData(WrapPeriodKind.Year, 2027, 1, 2026, 1)]
    public void Previous_CrossesTheYearChange(WrapPeriodKind kind, int y, int m, int prevY, int prevM)
    {
        var p = WrapPeriod.Containing(kind, Local(y, m, 15), DayOfWeek.Monday);
        Assert.Equal(new DateTime(prevY, prevM, 1), p.Previous.Start);
        Assert.Equal(p.Start, p.Previous.End);
        Assert.Equal(p, p.Previous.Next);
    }

    [Theory]
    [InlineData(WrapPeriodKind.Quarter, 3, 31, 1, 2026, 4)]
    [InlineData(WrapPeriodKind.Quarter, 11, 15, 10, 2027, 1)]
    [InlineData(WrapPeriodKind.HalfYear, 6, 30, 1, 2026, 7)]
    [InlineData(WrapPeriodKind.HalfYear, 7, 1, 7, 2027, 1)]
    [InlineData(WrapPeriodKind.Month, 2, 28, 2, 2026, 3)]
    public void CalendarPeriods_StartOnTheirFirstDay(WrapPeriodKind kind, int m, int d, int startM, int endY, int endM)
    {
        var p = WrapPeriod.Containing(kind, Local(2026, m, d, 23, 59), DayOfWeek.Sunday);
        Assert.Equal(new DateTime(2026, startM, 1), p.Start);
        Assert.Equal(new DateTime(endY, endM, 1), p.End); // exclusive: the next period's first day
        Assert.False(p.Contains(p.End));
        Assert.True(p.Contains(p.End.AddTicks(-1)));
    }

    [Fact]
    public void Labels_InTheUiCulture()
    {
        var en = CultureInfo.GetCultureInfo("en-US");
        var de = CultureInfo.GetCultureInfo("de-DE");
        var dec = new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 12, 1));
        Assert.Equal("December 2026", dec.Label(en));
        Assert.Equal("Dezember 2026", dec.Label(de));
        Assert.Equal("November", dec.Previous.Label(en, withYear: false));
        Assert.Equal("Nov 30 – Dec 6, 2026", new WrapPeriod(WrapPeriodKind.Week, new DateTime(2026, 11, 30)).Label(en));
        Assert.Equal("2026", new WrapPeriod(WrapPeriodKind.Year, new DateTime(2026, 1, 1)).Label(en));
        // Stable names for files and logs.
        Assert.Equal("2026-Q4", new WrapPeriod(WrapPeriodKind.Quarter, new DateTime(2026, 10, 1)).ToString());
        Assert.Equal("2026-H2", new WrapPeriod(WrapPeriodKind.HalfYear, new DateTime(2026, 7, 1)).ToString());
    }

    // ── Recaps per kind ──

    [Fact]
    public void Week_CountsItsSevenDays_ComparesWithTheWeekBefore()
    {
        var t = Song();
        var events = new List<PlayHistoryEvent>
        {
            Play(t, Local(2026, 11, 22, 23, 0)), // Sunday before: the previous week (from Monday)
            Play(t, Local(2026, 11, 23, 9)),     // previous week, Monday
            Play(t, Local(2026, 11, 29, 23, 30)),// previous week, Sunday night
            Play(t, Local(2026, 11, 30, 0, 0)),  // this week, first minute
            Play(t, Local(2026, 12, 2, 18)),
            Play(t, Local(2026, 12, 6, 23, 50)), // this week, last minutes
            Play(t, Local(2026, 12, 7, 8)),      // next week
        };
        var week = new WrapPeriod(WrapPeriodKind.Week, new DateTime(2026, 11, 30));
        var stats = WrapStatsBuilder.Build(events, Lib(t), week, nowLocal: Local(2026, 12, 20));

        Assert.Equal(3, stats.TotalPlays);
        Assert.Equal(7, stats.Timeline.Count);
        Assert.Equal(new DateTime(2026, 11, 30), stats.Timeline[0].Start);
        Assert.Equal(1, stats.Timeline[0].Plays);
        Assert.Equal(1, stats.Timeline[6].Plays);
        Assert.NotNull(stats.Previous);
        Assert.Equal(new DateTime(2026, 11, 23), stats.Previous!.Start);
        Assert.Equal(new DateTime(2026, 11, 30), stats.Previous.End);
        Assert.Equal(2, stats.Previous.Plays);
    }

    [Fact]
    public void EmptyPeriod_HasNoPlays_AndNoNumbers()
    {
        var t = Song();
        var events = new[] { Play(t, Local(2026, 9, 3)) };
        var stats = WrapStatsBuilder.Build(events, Lib(t), new WrapPeriod(WrapPeriodKind.Week, new DateTime(2026, 10, 5)),
            nowLocal: Local(2026, 12, 1));
        Assert.Equal(0, stats.TotalPlays);
        Assert.Empty(stats.TopTracks);
        Assert.Null(stats.Previous);
    }

    [Fact]
    public void Quarter_TimelineIsPerWeek_HalfAndYearPerMonth()
    {
        var t = Song();
        var events = new[] { Play(t, Local(2026, 10, 2)), Play(t, Local(2026, 12, 31, 20)) };
        var q4 = WrapStatsBuilder.Build(events, Lib(t), new WrapPeriod(WrapPeriodKind.Quarter, new DateTime(2026, 10, 1)),
            nowLocal: Local(2027, 1, 5));
        // 92 days: 13 weeks, the last day joining the last week (no one-day bar at the end).
        Assert.Equal(13, q4.Timeline.Count);
        Assert.All(q4.Timeline.Zip(q4.Timeline.Skip(1)), p => Assert.Equal(7, (p.Second.Start - p.First.Start).Days));
        Assert.Equal(2, q4.Timeline.Sum(b => b.Plays));
        Assert.Equal(1, q4.Timeline[^1].Plays); // Dec 31 is in it
        // Q1 2027 (90 days): 12 weeks and a six-day one, kept as a bar of its own.
        var q1 = WrapStatsBuilder.Build(events, Lib(t), new WrapPeriod(WrapPeriodKind.Quarter, new DateTime(2027, 1, 1)),
            nowLocal: Local(2027, 5, 1));
        Assert.Equal(0, q1.TotalPlays);
        Assert.Equal(new DateTime(2027, 3, 26), WrapStatsBuilder.Build(new[] { Play(t, Local(2027, 3, 30)) }, Lib(t),
            new WrapPeriod(WrapPeriodKind.Quarter, new DateTime(2027, 1, 1)), nowLocal: Local(2027, 5, 1)).Timeline[^1].Start);

        var h2 = WrapStatsBuilder.Build(events, Lib(t), new WrapPeriod(WrapPeriodKind.HalfYear, new DateTime(2026, 7, 1)),
            nowLocal: Local(2027, 1, 5));
        Assert.Equal(6, h2.Timeline.Count);
        Assert.Equal(new DateTime(2026, 12, 1), h2.Timeline[^1].Start);
    }

    [Fact]
    public void AllTime_RunsFromTheFirstPlay_WithNothingToCompare()
    {
        var t = Song();
        var events = new[] { Play(t, Local(2026, 9, 14)), Play(t, Local(2026, 11, 2)), Play(t, Local(2026, 12, 3)) };
        var stats = WrapStatsBuilder.Build(events, Lib(t), WrapPeriod.AllTime, nowLocal: Local(2026, 12, 5));

        Assert.Equal(3, stats.TotalPlays);
        Assert.Null(stats.Previous);
        Assert.Equal(new DateTime(2026, 9, 14), stats.RecordedSince);
        Assert.Equal(new[] { 9, 10, 11, 12 }, stats.Timeline.Select(b => b.Start.Month));

        // Past two years the bars are years.
        var long_ = events.Prepend(Play(t, Local(2023, 3, 1))).ToArray();
        var years = WrapStatsBuilder.Build(long_, Lib(t), WrapPeriod.AllTime, nowLocal: Local(2026, 12, 5));
        Assert.Equal(new[] { 2023, 2024, 2025, 2026 }, years.Timeline.Select(b => b.Start.Year));
        Assert.Equal(new[] { 1, 0, 0, 3 }, years.Timeline.Select(b => b.Plays));
    }

    [Fact]
    public void YearAndMonthOverloads_StayTheSame()
    {
        var t = Song();
        var events = new[] { Play(t, Local(2026, 6, 10)), Play(t, Local(2026, 5, 10)) };
        var byKind = WrapStatsBuilder.Build(events, Lib(t), new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 6, 1)), Local(2026, 12, 1));
        var byMonth = WrapStatsBuilder.Build(events, Lib(t), 2026, 6, Local(2026, 12, 1));
        Assert.Equal(byMonth.TotalPlays, byKind.TotalPlays);
        Assert.Equal("June 2026", byKind.PeriodLabel);
        Assert.True(byKind.IsMonth);
    }

    // ── Which periods have plays ──

    [Fact]
    public void PeriodIndex_ListsPeriodsWithCountedPlays_Only()
    {
        var t = Song();
        var events = new List<PlayHistoryEvent>
        {
            Play(t, Local(2026, 9, 2)),
            Play(t, new DateTime(2026, 10, 7, 12, 0, 0, DateTimeKind.Local)), // cut off a second later
            Play(t, new DateTime(2026, 10, 7, 12, 0, 1, DateTimeKind.Local)), // ran until November
            Play(t, Local(2026, 11, 3)),
            Play(t, Local(2026, 12, 1)),
        };
        var index = WrapPeriodIndex.PeriodsWithPlays(events, DayOfWeek.Monday);

        Assert.Equal(new[] { 9, 10, 11, 12 }, index[WrapPeriodKind.Month].Select(d => d.Month));
        Assert.Equal(new[] { new DateTime(2026, 7, 1), new DateTime(2026, 10, 1) }, index[WrapPeriodKind.Quarter]);
        Assert.Equal(new[] { new DateTime(2026, 7, 1) }, index[WrapPeriodKind.HalfYear]);
        Assert.Equal(new[] { new DateTime(2026, 1, 1) }, index[WrapPeriodKind.Year]);
        Assert.Equal(new[] { new DateTime(2026, 8, 31), new DateTime(2026, 10, 5), new DateTime(2026, 11, 2), new DateTime(2026, 11, 30) },
            index[WrapPeriodKind.Week]); // Wed Sep 2 -> Mon Aug 31 ...
    }

    [Fact]
    public void PeriodIndex_SkipsAMonthWhosePlaysWereAllCutOff()
    {
        var t = Song();
        var events = new List<PlayHistoryEvent>
        {
            Play(t, Local(2026, 9, 2)),
            Play(t, new DateTime(2026, 10, 31, 23, 59, 50, DateTimeKind.Local)), // cut off 15 s later
            Play(t, new DateTime(2026, 11, 1, 0, 0, 5, DateTimeKind.Local)),
        };
        var index = WrapPeriodIndex.PeriodsWithPlays(events, DayOfWeek.Monday);
        Assert.Equal(new[] { 9, 11 }, index[WrapPeriodKind.Month].Select(d => d.Month));
    }

    // ── The archive keeps a finished year's months, quarters and halves ──

    [Fact]
    public void Archive_FreezesMonthsQuartersAndHalves_OfAFinishedYear()
    {
        var t = Song();
        var events = new List<PlayHistoryEvent>
        {
            Play(t, Local(2026, 9, 2)), Play(t, Local(2026, 9, 20)),
            Play(t, Local(2026, 11, 5)), Play(t, Local(2026, 12, 24)),
            Play(t, Local(2027, 1, 3)), // the running year: not archived
        };
        new WrapArchiveService(_file).EnsureArchived(events, Lib(t), currentYear: 2027);

        var archive = new WrapArchiveService(_file); // from disk
        Assert.Equal(new[] { new DateTime(2026, 12, 1), new DateTime(2026, 11, 1), new DateTime(2026, 9, 1) },
            archive.ArchivedStarts(WrapPeriodKind.Month));
        Assert.Equal(new[] { new DateTime(2026, 10, 1), new DateTime(2026, 7, 1) }, archive.ArchivedStarts(WrapPeriodKind.Quarter));
        Assert.Equal(new[] { new DateTime(2026, 7, 1) }, archive.ArchivedStarts(WrapPeriodKind.HalfYear));
        Assert.Empty(archive.ArchivedStarts(WrapPeriodKind.Week));

        var sep = archive.GetPeriod(new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 9, 1)));
        Assert.Equal(2, sep!.TotalPlays);
        Assert.Equal(4, archive.GetPeriod(new WrapPeriod(WrapPeriodKind.HalfYear, new DateTime(2026, 7, 1)))!.TotalPlays);
        Assert.Null(archive.GetPeriod(new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 10, 1))));
        // The log began inside Q3 (Sep 2): partial. Q4 is whole.
        Assert.False(archive.IsPeriodComplete(new WrapPeriod(WrapPeriodKind.Quarter, new DateTime(2026, 7, 1))));
        Assert.True(archive.IsPeriodComplete(new WrapPeriod(WrapPeriodKind.Quarter, new DateTime(2026, 10, 1))));

        // ...and keeps them once the capped log no longer holds 2026.
        var trimmed = events.Skip(4).ToList();
        archive.EnsureArchived(trimmed, Lib(t), currentYear: 2027);
        Assert.Equal(2, new WrapArchiveService(_file).GetPeriod(new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 9, 1)))!.TotalPlays);
    }

    /// <summary>An archive written before periods existed (a year without Periods) gets its
    /// months from what the log still holds, once; an older build's file keeps loading.</summary>
    [Fact]
    public void Archive_LegacyYear_GetsItsMonthsOnce()
    {
        var t = Song();
        var legacy = """
            [{"Year":2025,"Stats":{"PeriodLabel":"2025","TotalPlays":3,"TotalMinutes":12},"SourceLogStartUtc":null,"IsComplete":true}]
            """;
        File.WriteAllText(_file, legacy);
        var events = new List<PlayHistoryEvent> { Play(t, Local(2025, 3, 3)), Play(t, Local(2025, 4, 3)) };

        var archive = new WrapArchiveService(_file);
        archive.EnsureArchived(events, Lib(t), currentYear: 2026);
        Assert.Equal(3, archive.GetYear(2025)!.TotalPlays); // the year's own snapshot untouched
        Assert.Equal(new[] { new DateTime(2025, 4, 1), new DateTime(2025, 3, 1) }, archive.ArchivedStarts(WrapPeriodKind.Month));

        // Filled once: a later play logged for 2025 does not add a month.
        events.Add(Play(t, Local(2025, 6, 3)));
        archive.EnsureArchived(events, Lib(t), currentYear: 2026);
        Assert.Equal(2, new WrapArchiveService(_file).ArchivedStarts(WrapPeriodKind.Month).Count);

        // The file still reads as a list of years an older build understands.
        using var doc = JsonDocument.Parse(File.ReadAllText(_file));
        var entry = doc.RootElement[0];
        Assert.Equal(2025, entry.GetProperty("Year").GetInt32());
        Assert.Equal("Month", entry.GetProperty("Periods")[0].GetProperty("Kind").GetString());
    }

    // ── Plays removed from the log (the play history's remove actions) ──

    /// <summary>Removing plays of an archived year: the year and its months, quarters and halves
    /// that held them are built again from the log, a period left without plays goes; the
    /// others are untouched. Removing everything empties the archive.</summary>
    [Fact]
    public void PlaysRemoved_RebuildsTheSavedPeriodsTheyWereIn()
    {
        var t = Song();
        var events = new List<PlayHistoryEvent>
        {
            Play(t, Local(2026, 1, 5)), Play(t, Local(2026, 9, 2)), Play(t, Local(2026, 9, 20)),
            Play(t, Local(2026, 11, 5)), Play(t, Local(2027, 1, 3)),
        };
        var archive = new WrapArchiveService(_file);
        archive.EnsureArchived(events, Lib(t), currentYear: 2027);
        Assert.Equal(4, archive.GetYear(2026)!.TotalPlays);
        Assert.False(archive.IsYearComplete(2026)); // the log began Jan 5

        // Remove September 20 (the day).
        var from = Local(2026, 9, 20, 0, 0).ToUniversalTime();
        var to = Local(2026, 9, 21, 0, 0).ToUniversalTime();
        events.RemoveAll(e => e.PlayedAtUtc >= from && e.PlayedAtUtc < to);
        archive.PlaysRemoved(from, to, events, Lib(t));

        var reloaded = new WrapArchiveService(_file);
        Assert.Equal(3, reloaded.GetYear(2026)!.TotalPlays);
        Assert.False(reloaded.IsYearComplete(2026)); // still from Jan 5
        Assert.Equal(1, reloaded.GetPeriod(new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 9, 1)))!.TotalPlays);
        Assert.Equal(1, reloaded.GetPeriod(new WrapPeriod(WrapPeriodKind.Quarter, new DateTime(2026, 7, 1)))!.TotalPlays);
        Assert.Equal(2, reloaded.GetPeriod(new WrapPeriod(WrapPeriodKind.HalfYear, new DateTime(2026, 7, 1)))!.TotalPlays);
        Assert.Equal(1, reloaded.GetPeriod(new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 11, 1)))!.TotalPlays);

        // Remove the rest of September: the month goes, its quarter keeps nothing either.
        from = Local(2026, 9, 1, 0, 0).ToUniversalTime();
        to = Local(2026, 10, 1, 0, 0).ToUniversalTime();
        events.RemoveAll(e => e.PlayedAtUtc >= from && e.PlayedAtUtc < to);
        reloaded.PlaysRemoved(from, to, events, Lib(t));
        Assert.Null(reloaded.GetPeriod(new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 9, 1))));
        Assert.Null(reloaded.GetPeriod(new WrapPeriod(WrapPeriodKind.Quarter, new DateTime(2026, 7, 1))));
        Assert.DoesNotContain(new DateTime(2026, 9, 1), reloaded.ArchivedStarts(WrapPeriodKind.Month));
        Assert.Equal(2, reloaded.GetYear(2026)!.TotalPlays);

        // Everything.
        events.Clear();
        reloaded.PlaysRemoved(DateTime.MinValue, DateTime.MaxValue, events, Lib(t));
        Assert.Empty(new WrapArchiveService(_file).ArchivedYears);
    }

    /// <summary>Lead 12-05: plays that arrive from another computer rebuild a saved year from
    /// the log, but only while the log still holds that year from its first day; a removal
    /// always rebuilds (the user took plays out).</summary>
    [Fact]
    public void PlaysThatArrived_RebuildASavedYear_OnlyWhileTheLogStillCoversIt()
    {
        var t = Song();
        var events = new List<PlayHistoryEvent> { Play(t, Local(2025, 12, 20)), Play(t, Local(2026, 9, 2)), Play(t, Local(2027, 1, 3)) };
        var archive = new WrapArchiveService(_file);
        archive.EnsureArchived(events, Lib(t), currentYear: 2027);
        Assert.Equal(1, archive.GetYear(2026)!.TotalPlays);

        // A play of September 10 arrives: the year and its month take it.
        var arrived = Play(t, Local(2026, 9, 10));
        events.Add(arrived);
        events.Sort((a, b) => a.PlayedAtUtc.CompareTo(b.PlayedAtUtc));
        archive.PlaysRemoved(arrived.PlayedAtUtc, arrived.PlayedAtUtc, events, Lib(t), onlyIfLogCovers: true);
        Assert.Equal(2, archive.GetYear(2026)!.TotalPlays);
        Assert.Equal(2, archive.GetPeriod(new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 9, 1)))!.TotalPlays);

        // The log was trimmed since (it starts in October now): the snapshot holds plays the log
        // lost, so an arriving play leaves it alone...
        var trimmed = new List<PlayHistoryEvent>
        {
            Play(t, Local(2026, 10, 1)), Play(t, Local(2026, 11, 2)), Play(t, Local(2026, 12, 3)), Play(t, Local(2027, 1, 3)),
        };
        var late = trimmed[1];
        archive.PlaysRemoved(late.PlayedAtUtc, late.PlayedAtUtc, trimmed, Lib(t), onlyIfLogCovers: true);
        Assert.Equal(2, archive.GetYear(2026)!.TotalPlays);
        // ...while a removal rebuilds it from what the log holds.
        archive.PlaysRemoved(late.PlayedAtUtc, late.PlayedAtUtc, trimmed, Lib(t));
        Assert.Equal(3, archive.GetYear(2026)!.TotalPlays);
    }
}
