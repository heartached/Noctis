using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-20, Settings › Statistics in design B ("make sure all of the placements are correct and
/// the information is accurate"): every figure of the tab equals a hand count of a small fixed log
/// and the Statistics page's own figure for the same period (StatisticsViewModel.Compute, what the
/// page's refresh runs, with All devices). The log holds a skipped play, a play cut off within
/// 30 s, a play of a song no longer in the library, a gap between days with music, a streak,
/// plays at known hours, an album with two artists' songs, and plays either side of midnight
/// (the 7-day period's first day) and of New Year (This Year).
/// </summary>
[Collection("Localization")]
public class SettingsStatisticsTabB1220Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "statsb-" + Guid.NewGuid().ToString("N"));
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

    /// <summary>Friday 2 January 2026, 3 PM, local.</summary>
    internal static readonly DateTime Now = new(2026, 1, 2, 15, 0, 0, DateTimeKind.Local);

    public SettingsStatisticsTabB1220Tests() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

    public void Dispose()
    {
        CultureInfo.CurrentCulture = _culture;
        try { Directory.Delete(_root, true); } catch { }
    }

    // ── The fixed library ──

    internal sealed class Fixture
    {
        public readonly FakeLibraryService Library = new();
        public readonly Guid AlphaId = Guid.NewGuid(), BetaId = Guid.NewGuid();
        public Track One = null!, Two = null!, Three = null!;
        public List<PlayHistoryEvent> Events = new();

        /// <param name="longNames">Ann, Alpha and One get names far longer than a column (placement tests).</param>
        public Fixture(bool longNames = false)
        {
            var ann = longNames ? "Ann " + new string('W', 80) : "Ann";
            var alpha = longNames ? "Alpha " + new string('W', 80) : "Alpha";
            var one = longNames ? "One " + new string('W', 80) : "One";
            // Album Alpha holds two artists' songs (Ann's and Bob's), its album artist is Ann.
            One = new Track { Title = one, Artist = ann, AlbumArtist = ann, Album = alpha, AlbumId = AlphaId,
                Duration = TimeSpan.FromMinutes(3), Codec = "Flac Audio", FilePath = "C:/M/one.flac",
                BitsPerSample = 16, SampleRate = 44_100, IsFavorite = true };
            Two = new Track { Title = "Two", Artist = "Bob", AlbumArtist = ann, Album = alpha, AlbumId = AlphaId,
                Duration = TimeSpan.FromMinutes(3), Codec = "Flac Audio", FilePath = "C:/M/two.flac",
                BitsPerSample = 24, SampleRate = 96_000 };
            Three = new Track { Title = "Three", Artist = "Cid", AlbumArtist = "Cid", Album = "Beta", AlbumId = BetaId,
                Duration = TimeSpan.FromMinutes(3), Codec = "MPEG Version 1 Audio, Layer 3", FilePath = "C:/M/three.mp3",
                SampleRate = 44_100 };
            Library.TrackList.AddRange(new[] { One, Two, Three });
            Library.Albums = new List<Album>
            {
                new() { Id = AlphaId, Name = alpha, Artist = ann },
                new() { Id = BetaId, Name = "Beta", Artist = "Cid" },
            };
            Library.ArtistList.AddRange(new[] { new Artist { Name = ann }, new Artist { Name = "Bob" }, new Artist { Name = "Cid" } });

            Add(One, 2025, 11, 10, 20, 0);          // 1  outside 30 days
            Add(One, 2025, 12, 20, 20, 0);          // 2  a streak of three days...
            Add(One, 2025, 12, 21, 20, 0);          // 3
            Add(One, 2025, 12, 22, 20, 0);          // 4  ...then a gap (23rd to 25th)
            Add(Two, 2025, 12, 26, 23, 50);         // 5  ten minutes before the 7 days begin
            Add(Three, 2025, 12, 27, 0, 0);         // 6  the 7 days' first minute (midnight)
            Add(One, 2025, 12, 31, 23, 50);         // 7  ten minutes before New Year
            Add(Three, 2026, 1, 1, 0, 10, 0);       // -- cut off within 30 s by the next: never counted
            Add(Two, 2026, 1, 1, 0, 10, 10);        // 8  This Year's first play
            Events.Add(Event(null, "Gone", "Dee", new DateTime(2026, 1, 1, 19, 0, 0, DateTimeKind.Local)));  // 9 no longer in the library
            Add(One, 2026, 1, 2, 19, 30, skipped: true);  // 10 skipped: a play, no time
            Add(Two, 2026, 1, 2, 19, 40);           // 11
        }

        private void Add(Track t, int y, int mo, int d, int h, int mi, int s = 0, bool skipped = false) =>
            Events.Add(Event(t, t.Title, t.Artist, new DateTime(y, mo, d, h, mi, s, DateTimeKind.Local), skipped));

        private static PlayHistoryEvent Event(Track? t, string title, string artist, DateTime local, bool skipped = false) => new()
        {
            Id = Guid.NewGuid(), TrackId = t?.Id ?? Guid.NewGuid(), Title = title, Artist = artist,
            PlayedAtUtc = local.ToUniversalTime(), Skipped = skipped,
        };

        /// <summary>What the Statistics page's refresh computes for <paramref name="period"/> (All devices).</summary>
        public StatisticsViewModel.StatisticsResult Page(ListeningPeriod period) =>
            StatisticsViewModel.Compute(Library.Tracks, Library.Albums, Library.Artists, Events, period, Now, null);
    }

    private static void Run(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            System.Threading.Thread.Sleep(2);
        }
        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }

    private SettingsViewModel Tab(Fixture f, IPlayHistoryService? log = null)
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), f.Library, log ?? new StatisticsNumbersTests.History(f.Events))
        {
            StatsNow = () => Now,
        };
        Run(vm.RefreshLibraryStatsAsync());
        return vm;
    }

    private static void Pick(SettingsViewModel vm, ListeningPeriod period)
    {
        vm.StatsPeriodChoice = vm.StatsPeriodOptions.Single(o => o.Period == period);
        // The pick refreshes on its own (fire and forget): wait for it.
        Run(vm.RefreshLibraryStatsAsync());
    }

    // The hand count, period by period: plays, time listened, days with music, the longest run of
    // days in a row inside the period (12-20..22 and 12-31..01-02 are three; This Year holds only
    // 01-01 and 01-02), the busiest hour,
    // the top lists with their counts (ties go to the more recently played, as on the page).
    public static IEnumerable<object[]> Periods() => new[]
    {
        new object[] { ListeningPeriod.AllTime, "11", "31 min", "9", "3 days", "Most played at 8 PM",
            "Ann 6|Bob 3|Dee 1|Cid 1", "Alpha/Ann 9|Beta/Cid 1", "One/Ann 6|Two/Bob 3|Gone/Dee 1|Three/Cid 1" },
        new object[] { ListeningPeriod.Last30Days, "10", "28 min", "8", "3 days", "Most played at 7 PM",
            "Ann 5|Bob 3|Dee 1|Cid 1", "Alpha/Ann 8|Beta/Cid 1", "One/Ann 5|Two/Bob 3|Gone/Dee 1|Three/Cid 1" },
        new object[] { ListeningPeriod.Last7Days, "6", "16 min", "4", "3 days", "Most played at 7 PM",
            "Bob 2|Ann 2|Dee 1|Cid 1", "Alpha/Ann 4|Beta/Cid 1", "Two/Bob 2|One/Ann 2|Gone/Dee 1|Three/Cid 1" },
        new object[] { ListeningPeriod.ThisYear, "4", "10 min", "2", "2 days", "Most played at 7 PM",
            "Bob 2|Ann 1|Dee 1", "Alpha/Ann 3", "Two/Bob 2|One/Ann 1|Gone/Dee 1" },
    };

    [AvaloniaTheory]
    [MemberData(nameof(Periods))]
    public void EveryPeriodFigure_IsTheHandCount_AndThePagesOwn(ListeningPeriod period, string plays, string time, string days,
        string streak, string peak, string artists, string albums, string songs)
    {
        var f = new Fixture();
        var vm = Tab(f);
        Pick(vm, period);
        var page = f.Page(period);

        Assert.Equal(plays, vm.TotalPlays);
        Assert.Equal(page.PlaysText, vm.TotalPlays);
        Assert.Equal(time, vm.TimeListened);
        Assert.Equal(page.ListeningTimeText, vm.TimeListened);
        Assert.Equal(days, vm.StatsDaysWithMusic);
        // Longest streak: inside the picked period on the tab (owner 12-20: it follows the pill);
        // the page's "Longest" line stays the record over the whole log.
        Assert.Equal(streak, vm.StatsLongestStreak);
        Assert.Equal("Longest: 3 days", page.LongestStreakText);
        Assert.Equal("1", vm.LibrarySummary.LikedText);
        Assert.Equal(peak, vm.StatsPeakHourText);
        Assert.Equal(page.HourBars.Select(b => (b.Count, b.BarHeight, b.IsPeak)), vm.StatsHourBars.Select(b => (b.Count, b.BarHeight, b.IsPeak)));

        Assert.Equal(artists, string.Join("|", vm.TopArtists.Select(a => $"{a.Name} {a.PlaysCountText}")));
        Assert.Equal(albums, string.Join("|", vm.TopAlbums.Select(a => $"{a.Title}/{a.Subtitle} {a.PlaysCountText}")));
        Assert.Equal(songs, string.Join("|", vm.StatsTopSongs.Select(a => $"{a.Title}/{a.Subtitle} {a.PlaysCountText}")));
        // The page's first five, row for row (same ranks, same tie order).
        Assert.Equal(page.TopArtists.Take(5).Select(a => (a.Rank, a.Name, a.Plays)), vm.TopArtists.Select(a => (a.Rank, a.Name, a.Plays)));
        Assert.Equal(page.TopAlbums.Take(5).Select(a => (a.Rank, a.Title, a.Subtitle, a.Plays)), vm.TopAlbums.Select(a => (a.Rank, a.Title, a.Subtitle, a.Plays)));
        Assert.Equal(page.TopTracks.Take(5).Select(a => (a.Rank, a.Title, a.Subtitle, a.Plays)), vm.StatsTopSongs.Select(a => (a.Rank, a.Title, a.Subtitle, a.Plays)));
    }

    // Hours by hand: All time 20:00 x4, 23:00 x2, 00:00 x2, 19:00 x3 (the cut-off 00:10:00 play is in none).
    [AvaloniaFact]
    public void PlaysByHour_CountsEachHour_AndTheAxisIsInTheUsersClock()
    {
        var f = new Fixture();
        var vm = Tab(f);

        var counts = vm.StatsHourBars.Select(b => b.Count).ToArray();
        Assert.Equal(24, counts.Length);
        Assert.Equal(4, counts[20]);
        Assert.Equal(2, counts[23]);
        Assert.Equal(2, counts[0]);
        Assert.Equal(3, counts[19]);
        Assert.Equal(11, counts.Sum());
        Assert.Equal(20, vm.StatsHourBars.Single(b => b.IsPeak).Hour);
        Assert.Equal(StatsHourBar.ChartHeight, vm.StatsHourBars[20].BarHeight);
        Assert.Equal(new[] { "12 AM", "6 AM", "12 PM", "6 PM", "11 PM" },
            new[] { vm.StatsAxis0, vm.StatsAxis6, vm.StatsAxis12, vm.StatsAxis18, vm.StatsAxis23 });

        // A 24-hour region writes the clock its way.
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        Run(vm.RefreshLibraryStatsAsync());
        Assert.Equal("Most played at 20:00", vm.StatsPeakHourText);
        Assert.Equal("00:00", vm.StatsAxis0);
        Assert.Equal("23:00", vm.StatsAxis23);
    }

    [AvaloniaFact]
    public void PeriodPill_ChangesEveryPeriodFigure_AndNoLibraryFigure()
    {
        var f = new Fixture();
        var vm = Tab(f);
        // The pill offers the page's four periods, in the page's words, All time first picked.
        Assert.Equal(new[] { "7 Days", "30 Days", "This Year", "All Time" }, vm.StatsPeriodOptions.Select(o => o.Label));
        Assert.Equal(ListeningPeriod.AllTime, vm.StatsPeriodChoice!.Period);

        (string, string, string, string, string, string, string, string, string) Library() =>
            (vm.LibrarySummary.SongsText, vm.LibrarySummary.AlbumsText, vm.LibrarySummary.ArtistsText,
             vm.LibrarySummary.DurationText, vm.LibrarySummary.AvgLengthText, vm.StatsAvgBitDepth, vm.StatsAvgSampleRate,
             string.Join(",", vm.StatsFormats.Select(x => $"{x.Label} {x.CountText}")), vm.LibrarySummary.Quality.LosslessShareText);
        var library = Library();
        // By hand: 3 songs, 2 albums, 3 artists, 9 min, 3:00, (16 + 24) / 2 bits, (44.1 + 96 + 44.1) / 3 kHz.
        Assert.Equal(("3", "2", "3", "9 min", "3:00", "20-bit", "61.4 kHz", "FLAC 2,MP3 1", "66.7% lossless"), library);
        var page = f.Page(ListeningPeriod.AllTime);
        Assert.Equal((page.AvgBitDepthText, page.AvgSampleRateText), (vm.StatsAvgBitDepth, vm.StatsAvgSampleRate));
        Assert.Equal(page.FormatBreakdown.Select(x => (x.Label, x.Count)), vm.StatsFormats.Select(x => (x.Label, x.Count)));

        var seen = new HashSet<string>();
        foreach (var period in new[] { ListeningPeriod.Last7Days, ListeningPeriod.Last30Days, ListeningPeriod.ThisYear, ListeningPeriod.AllTime })
        {
            Pick(vm, period);
            Assert.Equal(library, Library());
            seen.Add(string.Join(";", vm.TotalPlays, vm.TimeListened, vm.StatsDaysWithMusic,
                string.Join(",", vm.StatsHourBars.Select(b => b.Count)),
                string.Join(",", vm.TopArtists.Select(a => a.Plays)), string.Join(",", vm.TopAlbums.Select(a => a.Plays)),
                string.Join(",", vm.StatsTopSongs.Select(a => a.Plays)), vm.StatsRecentPlays.Count));
        }
        Assert.Equal(4, seen.Count);
    }

    // The pill's words are the UI language's whenever they are shown (the startup language can be
    // set after the view model is made), and a switch made in Settings rebuilds them.
    [AvaloniaFact]
    public void PeriodPill_SpeaksTheUiLanguage()
    {
        var vm = Tab(new Fixture());
        try
        {
            Loc.Instance.SetCulture("de");
            Assert.Equal(new[] { "7 Tage", "30 Tage", "Dieses Jahr", "Gesamt" }, vm.StatsPeriodOptions.Select(o => o.ToString()));
        }
        finally
        {
            Loc.Instance.SetCulture("en");
        }
    }

    [AvaloniaFact]
    public void History_IsThePagesList_NewestFirst_AtMostTwenty()
    {
        var f = new Fixture();
        var vm = Tab(f);
        var page = f.Page(ListeningPeriod.AllTime);

        var rows = vm.StatsRecentPlays.OfType<StatsPlayRow>().ToList();
        Assert.Equal(new[] { "Two", "One", "Gone", "Two", "One", "Three", "Two", "One", "One", "One", "One" }, rows.Select(r => r.Title));
        Assert.Equal(page.HistoryRows.OfType<StatsPlayRow>().Select(r => (r.Title, r.Artist, r.TimeText)), rows.Select(r => (r.Title, r.Artist, r.TimeText)));
        Assert.Equal(page.HistoryRows.OfType<StatsDayHeader>().Select(d => d.Text), vm.StatsRecentPlays.OfType<StatsDayHeader>().Select(d => d.Text));
        Assert.Equal("Today", ((StatsDayHeader)vm.StatsRecentPlays[0]).Text);

        // A long log: the newest twenty, the page's first twenty.
        var t = f.One;
        f.Events = Enumerable.Range(0, 300).Select(i => new PlayHistoryEvent
        {
            Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = t.Artist,
            PlayedAtUtc = Now.AddMinutes(-10 * (300 - i)).ToUniversalTime(),
        }).ToList();
        vm = Tab(f);
        var many = vm.StatsRecentPlays.OfType<StatsPlayRow>().ToList();
        Assert.Equal(StatisticsViewModel.SettingsRecentCount, many.Count);
        Assert.Equal(f.Page(ListeningPeriod.AllTime).HistoryRows.OfType<StatsPlayRow>().Take(20).Select(r => r.PlayId), many.Select(r => r.PlayId));
    }

    [AvaloniaFact]
    public void EmptyStates_SayThePagesLines_NotZeros()
    {
        var empty = new Fixture();
        empty.Events.Clear();
        var vm = Tab(empty);
        Assert.False(vm.HasPlays);
        Assert.Equal("No plays recorded yet — playback history is logged from now on", vm.StatsEmptyText);
        Assert.Empty(vm.StatsRecentPlays);

        var f = new Fixture();
        vm = Tab(f);
        f.Events.RemoveAll(e => e.PlayedAtUtc > new DateTime(2025, 12, 1).ToUniversalTime());
        vm = Tab(f);
        Pick(vm, ListeningPeriod.Last7Days);
        Assert.False(vm.HasPlays);
        Assert.Equal("No plays in this period", vm.StatsEmptyText);
        Pick(vm, ListeningPeriod.AllTime);
        Assert.True(vm.HasPlays);
    }

    // Clear history on the tab is the page's: the same question (with the period's count) and the
    // same plays gone, every play of the period, not only the twenty listed.
    [AvaloniaFact]
    public void ClearHistory_TakesWhatThePagesButtonTakes()
    {
        var pageLog = Logged(out var library, "page");
        var tabLog = Logged(out var tabLibrary, "tab");

        // The page, This Year: its list's plays and the cut-off one.
        var page = new StatisticsViewModel(library, pageLog) { OwnDeviceIds = () => Array.Empty<string>(), Period = ListeningPeriod.ThisYear };
        Run(page.RefreshAsync());
        Views.ConfirmationRequest? asked = null;
        page.ConfirmClearHistory = r => { asked = r; return Task.FromResult(true); };
        Run(page.ClearHistoryCommand.ExecuteAsync(null));

        var vm = new SettingsViewModel(new PersistenceService(Path.Combine(_root, "s")), tabLibrary, tabLog) { StatsNow = () => DateTime.Now };
        Run(vm.RefreshLibraryStatsAsync());
        Pick(vm, ListeningPeriod.ThisYear);
        Views.ConfirmationRequest? tabAsked = null;
        vm.ConfirmClearStatsHistory = r => { tabAsked = r; return Task.FromResult(true); };
        Run(vm.ClearStatsHistoryCommand.ExecuteAsync(null));

        Assert.NotNull(asked);
        Assert.Equal(asked, tabAsked with { Details = asked!.Details });
        Assert.Equal(asked.Details, tabAsked!.Details);
        Assert.Equal(pageLog.Events.Select(e => e.PlayedAtUtc), tabLog.Events.Select(e => e.PlayedAtUtc));
        Assert.Equal(10, tabLog.Events.Count);
        Assert.False(vm.HasPlays);
        Assert.Equal("No plays in this period", vm.StatsEmptyText);
    }

    /// <summary>A real log: 25 plays this year (more than the tab lists), a burst cut off within
    /// 30 s, and plays from last year. The same times in every copy, so two logs can be compared.</summary>
    private PlayHistoryService Logged(out FakeLibraryService library, string name)
    {
        library = new FakeLibraryService();
        var song = new Track { Title = "Song", Artist = "Artist", Album = "A", Duration = TimeSpan.FromMinutes(3) };
        library.TrackList.Add(song);
        var log = new PlayHistoryService(Path.Combine(_root, name, "play_history.json"));
        foreach (var at in LogTimes()) log.RecordPlay(song, at.ToUniversalTime());
        return log;
    }

    private static readonly DateTime LogNow = DateTime.Now;

    private static IEnumerable<DateTime> LogTimes()
    {
        var jan1 = new DateTime(LogNow.Year, 1, 1, 0, 0, 0, DateTimeKind.Local);
        foreach (var d in Enumerable.Range(0, 10)) yield return jan1.AddDays(-30 + d).AddHours(12);
        var start = LogNow.AddHours(-30) > jan1 ? LogNow.AddHours(-30) : jan1;
        foreach (var k in Enumerable.Range(0, 25)) yield return start.AddMinutes(k * 5);
        yield return start.AddMinutes(125);
        yield return start.AddMinutes(125).AddSeconds(1);
    }

    // While the tab is shown, a play logged refreshes it (the log is looked at, not recomputed, until it changes).
    [AvaloniaFact]
    public async Task APlayLogged_WhileTheTabIsShown_RefreshesIt()
    {
        var interval = SettingsViewModel.StatsWatchInterval;
        SettingsViewModel.StatsWatchInterval = TimeSpan.FromMilliseconds(50);
        try
        {
            var path = Path.Combine(_root, "live", "play_history.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var log = new PlayHistoryService(path);
            var library = new FakeLibraryService();
            var song = new Track { Title = "Song", Artist = "Artist", Album = "A", Duration = TimeSpan.FromMinutes(3) };
            library.TrackList.Add(song);
            log.RecordPlay(song, DateTime.UtcNow.AddHours(-1));
            var vm = new SettingsViewModel(new PersistenceService(Path.Combine(_root, "live-s")), library, log) { IsSettingsShown = () => true };
            vm.SelectedSettingsTab = SettingsViewModel.TabStatistics;
            vm.RefreshShownTabData();
            for (var k = 0; k < 100 && vm.TotalPlays != "1"; k++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
            Assert.Equal("1", vm.TotalPlays);

            log.RecordPlay(song);
            for (var k = 0; k < 200 && vm.TotalPlays != "2"; k++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
            Assert.Equal("2", vm.TotalPlays);

            // Settings closed: the watch stops (a play then waits for the next open).
            vm.IsSettingsShown = () => false;
            for (var k = 0; k < 20; k++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
            log.RecordPlay(song);
            for (var k = 0; k < 30; k++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
            Assert.Equal("2", vm.TotalPlays);
        }
        finally
        {
            SettingsViewModel.StatsWatchInterval = interval;
        }
    }

    // Numbers are the page's in any number format (the page's Count: the region's grouping).
    [AvaloniaFact]
    public void Numbers_FollowTheNumberFormat_LikeThePage()
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        var seed = StatisticsRevampShotsTests.OwnerLike();
        var vm = new SettingsViewModel(new PersistenceService(_root), seed.Library, new StatisticsNumbersTests.History(seed.Events));
        Run(vm.RefreshLibraryStatsAsync());
        var page = StatisticsViewModel.Compute(seed.Library.Tracks, seed.Library.Albums, seed.Library.Artists, seed.Events,
            ListeningPeriod.AllTime, DateTime.Now, null);

        Assert.Contains(".", vm.TotalPlays);
        Assert.Equal(page.PlaysText, vm.TotalPlays);
        Assert.Equal(page.ListeningTimeText, vm.TimeListened);
        Assert.Equal(page.DaysWithMusicText, vm.StatsDaysWithMusic);
        Assert.Equal(page.AvgSampleRateText, vm.StatsAvgSampleRate);
    }
}
