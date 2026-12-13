using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

public class WrapArchiveServiceTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"wrap_archive_test_{Guid.NewGuid():N}.json");

    private string DaysFile => Path.ChangeExtension(_file, ".days.json");

    public void Dispose()
    {
        if (File.Exists(_file)) File.Delete(_file);
        if (File.Exists(DaysFile)) File.Delete(DaysFile);
        try { if (Directory.Exists(_logDir)) Directory.Delete(_logDir, true); } catch { }
    }

    private readonly string _logDir = Path.Combine(Path.GetTempPath(), "NoctisTests", "wrap-days-" + Guid.NewGuid().ToString("N"));

    private static Track MakeTrack(string title, string artist, string album, string genre) => new()
    {
        Title = title,
        Artist = artist,
        Album = album,
        Genre = genre,
        Duration = TimeSpan.FromMinutes(4),
    };

    private static PlayHistoryEvent Play(Track t, DateTime localTime) => new()
    {
        TrackId = t.Id,
        Title = t.Title,
        Artist = t.Artist,
        PlayedAtUtc = localTime.ToUniversalTime(),
    };

    [Fact]
    public void EnsureArchived_FreezesPastYear_AndSurvivesReload()
    {
        var t = MakeTrack("Song", "Artist", "Album", "Pop");
        var byId = new Dictionary<Guid, Track> { [t.Id] = t };
        var events = new List<PlayHistoryEvent>
        {
            Play(t, new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Local)),
            Play(t, new DateTime(2024, 6, 1, 12, 0, 0, DateTimeKind.Local)),
            Play(t, new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local)), // current year, ignored
        };

        var archive = new WrapArchiveService(_file);
        archive.EnsureArchived(events, byId, currentYear: 2026);

        // Fresh instance reads from disk — verifies the JSON round-trips.
        var reloaded = new WrapArchiveService(_file);
        Assert.Contains(2024, reloaded.ArchivedYears);
        Assert.DoesNotContain(2026, reloaded.ArchivedYears);

        var stats = reloaded.GetYear(2024);
        Assert.NotNull(stats);
        Assert.Equal(2, stats!.TotalPlays);
        Assert.NotEmpty(stats.TopArtists); // IReadOnlyList survived deserialization
        Assert.Equal("Artist", stats.TopArtists[0].Name);
    }

    [Fact]
    public void EnsureArchived_DoesNotReArchiveExistingYear()
    {
        var t = MakeTrack("Song", "Artist", "Album", "Pop");
        var byId = new Dictionary<Guid, Track> { [t.Id] = t };
        var events = new List<PlayHistoryEvent>
        {
            Play(t, new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Local)),
        };

        var archive = new WrapArchiveService(_file);
        archive.EnsureArchived(events, byId, currentYear: 2026);

        // A later run with more 2024 events must not overwrite the frozen snapshot.
        events.Add(Play(t, new DateTime(2024, 6, 1, 12, 0, 0, DateTimeKind.Local)));
        archive.EnsureArchived(events, byId, currentYear: 2026);

        Assert.Single(archive.ArchivedYears);
        Assert.Equal(1, archive.GetYear(2024)!.TotalPlays); // still the original snapshot
    }

    [Fact]
    public void EnsureArchived_MarksAYearPartial_WhenTheLogStartsInsideIt()
    {
        var t = MakeTrack("Song", "Artist", "Album", "Pop");
        var byId = new Dictionary<Guid, Track> { [t.Id] = t };

        // The 10k cap has already trimmed everything before May, so this snapshot can
        // only ever cover part of 2024.
        var trimmed = new List<PlayHistoryEvent>
        {
            Play(t, new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Local)),
        };

        var archive = new WrapArchiveService(_file);
        archive.EnsureArchived(trimmed, byId, currentYear: 2026);

        Assert.False(archive.IsYearComplete(2024));
        Assert.True(archive.IsYearComplete(2023)); // unarchived years are not "partial"
    }

    [Fact]
    public void EnsureArchived_MarksAYearComplete_WhenTheLogPredatesIt()
    {
        var t = MakeTrack("Song", "Artist", "Album", "Pop");
        var byId = new Dictionary<Guid, Track> { [t.Id] = t };
        var events = new List<PlayHistoryEvent>
        {
            Play(t, new DateTime(2023, 11, 1, 12, 0, 0, DateTimeKind.Local)),
            Play(t, new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Local)),
        };

        var archive = new WrapArchiveService(_file);
        archive.EnsureArchived(events, byId, currentYear: 2026);

        Assert.True(archive.IsYearComplete(2024));
    }

    [Fact]
    public void EnsureArchived_ReplacesAPartialSnapshot_WhenALaterLogReachesFurtherBack()
    {
        var t = MakeTrack("Song", "Artist", "Album", "Pop");
        var byId = new Dictionary<Guid, Track> { [t.Id] = t };

        var archive = new WrapArchiveService(_file);
        archive.EnsureArchived(new List<PlayHistoryEvent>
        {
            Play(t, new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Local)),
        }, byId, currentYear: 2026);

        Assert.False(archive.IsYearComplete(2024));
        Assert.Equal(1, archive.GetYear(2024)!.TotalPlays);

        // A restored play_history.json reaches back past the start of the year.
        archive.EnsureArchived(new List<PlayHistoryEvent>
        {
            Play(t, new DateTime(2023, 12, 1, 12, 0, 0, DateTimeKind.Local)),
            Play(t, new DateTime(2024, 2, 1, 12, 0, 0, DateTimeKind.Local)),
            Play(t, new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Local)),
        }, byId, currentYear: 2026);

        Assert.True(archive.IsYearComplete(2024));
        Assert.Equal(2, archive.GetYear(2024)!.TotalPlays);
        Assert.Single(archive.ArchivedYears, y => y == 2024);
    }

    // ── Weeks after the capped log trims their plays (12-13) ──

    private static string Json(WrapStats stats) => System.Text.Json.JsonSerializer.Serialize(stats);

    /// <summary>Every week touching November 2026, for a week that starts on <paramref name="firstDay"/>.</summary>
    private static List<WrapPeriod> NovemberWeeks(DayOfWeek firstDay)
    {
        var weeks = new List<WrapPeriod>();
        for (var w = WrapPeriod.Containing(WrapPeriodKind.Week, new DateTime(2026, 10, 25), firstDay); w.Start < new DateTime(2026, 12, 1); w = w.Next)
            weeks.Add(w);
        return weeks;
    }

    /// <summary>
    /// 12-13: old weeks vanished once the capped play log trimmed their plays (the archive saved
    /// a finished year's months, quarters and halves, never weeks: their first day follows the UI
    /// language). The days the cap trims are saved now, and a week is built from them: every week
    /// before the trim shows exactly what it showed before (plays, minutes, top songs / artists /
    /// albums / genres, clock, timeline, comparison, short plays), for a week that starts on
    /// Sunday and one that starts on Monday alike, after the archive is read back from disk.
    /// </summary>
    [Fact]
    public void WeeksTheLogTrimmed_ShowTheSameNumbers_WhicheverDayTheWeekStarts()
    {
        var a = MakeTrack("Alpha", "First Artist", "Record One", "Rock");
        var b = MakeTrack("Bravo", "First Artist feat. Guest", "Record One", "Rock; Pop");
        var c = MakeTrack("Charlie", "Second Artist", "Record Two", "Jazz");
        var d = MakeTrack("Delta", "Third Artist", "Record Three", "");
        d.Duration = TimeSpan.FromMinutes(3);
        a.AlbumId = b.AlbumId = Track.ComputeAlbumId("First Artist", "Record One");
        c.AlbumId = Track.ComputeAlbumId("Second Artist", "Record Two");
        d.AlbumId = Track.ComputeAlbumId("Third Artist", "Record Three");
        a.AlbumArtworkPath = b.AlbumArtworkPath = "A:/one.jpg";
        var gone = MakeTrack("Gone", "Left Artist", "Gone Album", "Pop"); // its file left the library
        var byId = new[] { a, b, c, d }.ToDictionary(t => t.Id);

        var log = new PlayHistoryService(Path.Combine(_logDir, "play_history.json"), maxEvents: 120);
        var archive = new WrapArchiveService(_file);
        // As MainWindowViewModel.OnPlaysTrimmedForWrap: the trimmed plays' days, from the log before.
        log.PlaysTrimmed += (before, count) =>
            archive.ArchiveDays(before, byId, archive.MissingDays(before.Take(count).Select(e => e.PlayedAtUtc.ToLocalTime().Date)));

        var songs = new[] { a, b, c, d, a, gone, c, a };
        var played = 0;
        for (var day = new DateTime(2026, 11, 2); day <= new DateTime(2026, 11, 22); day = day.AddDays(1))
        {
            if (day.Day % 6 == 0) continue; // a day off now and then
            var at = day.AddHours(8 + day.Day % 9);
            for (var i = 0; i < 5; i++)
            {
                var song = songs[(day.Day + i) % songs.Length];
                log.RecordPlay(song, at.ToUniversalTime());
                if (i == 3 && day.Day % 4 == 0) log.RecordSkip(song);
                played++;
                // Mostly a whole song apart; sometimes cut off after 2 minutes, or after 10 seconds (a short play).
                at = at.AddMinutes(i == 1 ? 2 : 7);
                if (i == 2 && day.Day % 3 == 0) at = at.AddMinutes(-7).AddSeconds(10);
            }
        }
        Assert.True(played < 120); // nothing trimmed yet
        Assert.Empty(archive.Days);
        var now = new DateTime(2026, 12, 31, 12, 0, 0);
        var expected = new Dictionary<WrapPeriod, string>();
        foreach (var firstDay in new[] { DayOfWeek.Sunday, DayOfWeek.Monday })
            foreach (var week in NovemberWeeks(firstDay))
                expected[week] = Json(WrapStatsBuilder.Build(log.Events, byId, week, now));
        var mondayWeek = new WrapPeriod(WrapPeriodKind.Week, new DateTime(2026, 11, 2));
        var sundayWeek = new WrapPeriod(WrapPeriodKind.Week, new DateTime(2026, 11, 8));
        Assert.Equal(log.Events.Count(e => e.PlayedAtUtc.ToLocalTime().Date <= new DateTime(2026, 11, 8)),
            WrapStatsBuilder.Build(log.Events, byId, mondayWeek, now).TotalPlays + WrapStatsBuilder.Build(log.Events, byId, mondayWeek, now).ShortPlays);

        // December plays push the oldest out of the capped log: up to the middle of Nov 13.
        var firstLeft = log.Events.First(e => e.PlayedAtUtc.ToLocalTime().Date == new DateTime(2026, 11, 13));
        var toTrim = 120 - log.Events.Count + log.Events.ToList().IndexOf(firstLeft) + 2;
        var dec = new DateTime(2026, 12, 10, 9, 0, 0);
        for (var i = 0; i < toTrim; i++) log.RecordPlay(c, dec.AddMinutes(10 * i).ToUniversalTime());
        Assert.Equal(new DateTime(2026, 11, 13), log.Events[0].PlayedAtUtc.ToLocalTime().Date); // Nov 13 only partly held
        Assert.True(log.Events[0].PlayedAtUtc > firstLeft.PlayedAtUtc);
        foreach (var week in expected.Keys.Where(w => w.Start <= new DateTime(2026, 11, 13) && w.End > new DateTime(2026, 11, 2)))
            Assert.NotEqual(expected[week], Json(WrapStatsBuilder.Build(log.Events, byId, week, now))); // the log alone lost them

        var reloaded = new WrapArchiveService(_file).Days;
        Assert.Equal(new DateTime(2026, 11, 2), reloaded[0].Date);
        Assert.Equal(new DateTime(2026, 11, 13), reloaded[^1].Date);
        foreach (var (week, json) in expected)
            Assert.Equal(json, Json(WrapStatsBuilder.Build(log.Events, byId, week, now, reloaded)));

        // The same plays regroup with the first day: Nov 8 (a Sunday) ends one week and starts the other.
        var nov8 = reloaded.Single(x => x.Date == new DateTime(2026, 11, 8)).Plays;
        Assert.True(nov8 > 0);
        var monday = WrapStatsBuilder.Build(log.Events, byId, mondayWeek, now, reloaded);
        var mondayBefore = WrapStatsBuilder.Build(log.Events, byId, mondayWeek with { Start = mondayWeek.Start.AddDays(-1) }, now, reloaded);
        var sunday = WrapStatsBuilder.Build(log.Events, byId, sundayWeek, now, reloaded);
        Assert.Equal(reloaded.Where(x => x.Date >= mondayWeek.Start && x.Date < mondayWeek.End).Sum(x => x.Plays), monday.TotalPlays);
        Assert.Equal(expected[sundayWeek], Json(sunday)); // Nov 8 to 14: saved days and the log's
        Assert.Equal(monday.TotalPlays - nov8, mondayBefore.TotalPlays);
    }

    /// <summary>
    /// 12-13: a play removed (Statistics › Play History) from a day the capped log had trimmed part
    /// of stayed in the saved copy of that day (wrap_archive.days.json), and the Wrap built from it
    /// still counted it. The saved day now takes it out: plays, minutes, plays per hour and per
    /// song (a song left with no play that day goes), read back from disk.
    /// </summary>
    [Fact]
    public void APlayRemovedFromASavedDay_LeavesTheSavedDay()
    {
        var a = MakeTrack("Alpha", "First Artist", "Record One", "Rock");
        var b = MakeTrack("Bravo", "Second Artist", "Record Two", "Jazz");
        var c = MakeTrack("Charlie", "Third Artist", "Record Three", "Pop");
        var byId = new[] { a, b, c }.ToDictionary(t => t.Id);
        var log = new PlayHistoryService(Path.Combine(_logDir, "play_history.json"), maxEvents: 10);
        var archive = new WrapArchiveService(_file);
        log.PlaysTrimmed += (before, count) =>
            archive.ArchiveDays(before, byId, archive.MissingDays(before.Take(count).Select(e => e.PlayedAtUtc.ToLocalTime().Date)));

        // Nov 2: six plays from 10:00, ten minutes apart, then six on Nov 3: the first two of Nov 2 are trimmed.
        var nov2 = new DateTime(2026, 11, 2, 10, 0, 0, DateTimeKind.Local);
        var songs = new[] { a, b, a, c, a, b };
        for (var i = 0; i < 6; i++) log.RecordPlay(songs[i], nov2.AddMinutes(10 * i).ToUniversalTime());
        var nov3 = new DateTime(2026, 11, 3, 9, 0, 0, DateTimeKind.Local);
        for (var i = 0; i < 6; i++) log.RecordPlay(b, nov3.AddMinutes(10 * i).ToUniversalTime());
        var all = log.Events.ToList();
        Assert.Equal(10, all.Count);
        var saved = Assert.Single(archive.Days, d => d.Date == nov2.Date);
        Assert.Equal(6, saved.Plays);

        // Remove Charlie's play at 10:30, the second of Nov 2 still in the log.
        var charlie = log.Events.Single(e => e.TrackId == c.Id);
        var removed = log.RemovePlays(new[] { charlie.Id!.Value });
        var now = new DateTime(2026, 12, 31, 12, 0, 0);
        var week = new WrapPeriod(WrapPeriodKind.Week, new DateTime(2026, 11, 2));
        Assert.Equal(12, WrapStatsBuilder.Build(log.Events, byId, week, now, archive.Days).TotalPlays); // the stale saved day: still 6

        archive.PlaysLeftSavedDays(removed, log.Events, byId); // as MainWindowViewModel.OnPlaysLeftForWrap

        // What the whole day would be without the removed play: the trimmed two plus the log's three.
        var trimmed = new List<PlayHistoryEvent>
        {
            Play(a, nov2), Play(b, nov2.AddMinutes(10)),
        };
        var expected = WrapStatsBuilder.DaysOf(trimmed.Concat(log.Events).ToList(), byId, onlyDates: new HashSet<DateTime> { nov2.Date }).Single();
        foreach (var day in new[] { archive.Days.Single(d => d.Date == nov2.Date), new WrapArchiveService(_file).Days.Single(d => d.Date == nov2.Date) })
        {
            Assert.Equal(5, day.Plays);
            Assert.Equal(expected.Plays, day.Plays);
            Assert.Equal(expected.Minutes, day.Minutes, 6);
            Assert.Equal(expected.ShortPlays, day.ShortPlays);
            Assert.Equal(expected.Hours, day.Hours);
            Assert.DoesNotContain(day.Tracks, t => t.TrackId == c.Id);
            Assert.Equal(expected.Tracks.Select(t => (t.TrackId, t.Plays, t.LastSecond)), day.Tracks.Select(t => (t.TrackId, t.Plays, t.LastSecond)));
        }
        Assert.Equal(11, WrapStatsBuilder.Build(log.Events, byId, week, now, archive.Days).TotalPlays);
    }

    /// <summary>The days file keeps what a newer build wrote that this one does not know, and a
    /// missing or broken one is no days (wrap_archive.json, as every build reads it, is untouched).</summary>
    [Fact]
    public void TheDaysFile_KeepsANewerBuildsMembers_AndABrokenOneIsNoDays()
    {
        var t = MakeTrack("Song", "Artist", "Album", "Pop");
        var byId = new Dictionary<Guid, Track> { [t.Id] = t };
        File.WriteAllText(DaysFile, $$"""
            {"Version":1,"Later":"x","Tracks":[["{{t.Id:N}}","Song","Artist"]],
             "Days":[{"D":"2026-11-02","P":1,"M":4,"S":0,"H":[0,0,0,0,0,0,0,0,0,0,0,0,1,0,0,0,0,0,0,0,0,0,0,0],"T":[[0,1,43200]],"Mood":"calm"}]}
            """);
        var archive = new WrapArchiveService(_file);
        Assert.Equal(1, Assert.Single(archive.Days).Tracks.Single(x => x.TrackId == t.Id).Plays);

        var log = new List<PlayHistoryEvent> { Play(t, new DateTime(2026, 11, 3, 12, 0, 0, DateTimeKind.Local)) };
        archive.ArchiveDays(log, byId, new[] { new DateTime(2026, 11, 3) });

        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(DaysFile))!;
        Assert.Equal("x", saved["Later"]!.GetValue<string>());
        Assert.Equal("calm", saved["Days"]![0]!["Mood"]!.GetValue<string>());
        Assert.Equal(2, new WrapArchiveService(_file).Days.Count);
        Assert.False(File.Exists(_file)); // the years' file is not written for days

        File.WriteAllText(DaysFile, "{ not json");
        Assert.Empty(new WrapArchiveService(_file).Days);
    }
}
