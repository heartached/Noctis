using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 Settings sweep: a play counts when the next play did not cut it off within 30 seconds
/// (WrapStatsBuilder.MinimumPlay), and its time runs until that next play. "Next" was the next
/// play in the whole log, whatever device logged it. A phone and this computer playing at the
/// same time interleave in the log, so with All devices picked every play followed by the
/// other device's within 30 seconds dropped out, and the rest lost time: All devices showed
/// fewer plays than This computer and the phone alone added up to. A device plays one song at a
/// time, so a play ends at the latest where the next play OF THE SAME DEVICE starts.
/// </summary>
public class StatisticsTwoDevicesAtOnce1219Tests
{
    private static readonly Track Song = new() { Title = "Song", Artist = "Artist", Album = "Album", Duration = TimeSpan.FromMinutes(3) };

    /// <summary>This computer plays a 3-minute song every 3 minutes from 10:00; the phone does
    /// the same 10 seconds later each time (12 plays each, today).</summary>
    private static List<PlayHistoryEvent> TwoDevicesAtOnce(DateTime todayLocal)
    {
        var start = todayLocal.Date.AddHours(10).ToUniversalTime();
        var events = new List<PlayHistoryEvent>();
        for (var i = 0; i < 12; i++)
        {
            events.Add(new PlayHistoryEvent { Id = Guid.NewGuid(), TrackId = Song.Id, Title = Song.Title, Artist = Song.Artist, PlayedAtUtc = start.AddMinutes(3 * i) });
            events.Add(new PlayHistoryEvent { Id = Guid.NewGuid(), TrackId = Song.Id, Title = Song.Title, Artist = Song.Artist, PlayedAtUtc = start.AddMinutes(3 * i).AddSeconds(10), Device = "phone-1" });
        }
        return events;
    }

    private static DateTime Now => DateTime.Today.AddHours(20);

    // Before the fix: 12 (every computer play cut off by the phone's 10 s later), not 24.
    [Fact]
    public void Report_CountsEveryPlayOfBothDevices()
    {
        var events = TwoDevicesAtOnce(Now);
        var report = ListeningReportBuilder.Build(events, new PlayEventResolver(new[] { Song }), ListeningPeriod.AllTime, Now);

        Assert.Equal(24, report.Plays);
        Assert.Equal(0, report.LoggedShortPlays);
        // Each play ran its whole 3 minutes on its own device (the last of each: its length).
        Assert.Equal(TimeSpan.FromMinutes(3 * 24).Ticks, report.ListenedTicks);
    }

    [Fact]
    public void Wrap_CountsEveryPlayOfBothDevices()
    {
        var events = TwoDevicesAtOnce(Now);
        var byId = new Dictionary<Guid, Track> { [Song.Id] = Song };

        var wrap = WrapStatsBuilder.Build(events, byId, WrapPeriod.Containing(WrapPeriodKind.Month, Now, DayOfWeek.Sunday), Now);
        var day = WrapStatsBuilder.DaysOf(events, byId).Single();

        Assert.Equal(24, wrap.TotalPlays);
        Assert.Equal(0, wrap.ShortPlays);
        Assert.Equal(72, wrap.TotalMinutes);
        Assert.Equal(24, day.Plays);
        Assert.Equal(0, day.ShortPlays);
        Assert.Equal(72, day.Minutes, 3);
    }

    [Fact]
    public void PeriodIndex_ADayWithOnlyInterleavedPlaysStillHasPlays()
    {
        // The computer's only play of a month starts 10 s before it ends; the phone's first play
        // of the next month 5 s after midnight. The computer's play was "cut off" by the phone's.
        var boundary = new DateTime(Now.Year, Now.Month, 1).AddMonths(-1);
        var at = Now.Date.AddHours(10).ToUniversalTime();
        var events = new List<PlayHistoryEvent>
        {
            new() { TrackId = Song.Id, Title = "A", Artist = "B", PlayedAtUtc = boundary.AddSeconds(-10).ToUniversalTime() },
            new() { TrackId = Song.Id, Title = "A", Artist = "B", PlayedAtUtc = boundary.AddSeconds(5).ToUniversalTime(), Device = "phone-1" },
            new() { TrackId = Song.Id, Title = "A", Artist = "B", PlayedAtUtc = at },
        };
        var withPlays = WrapPeriodIndex.PeriodsWithPlays(events, DayOfWeek.Sunday);
        Assert.Contains(boundary.AddMonths(-1), withPlays[WrapPeriodKind.Month]);

        // The computer alone, a burst of its own: still left out (the rule itself is unchanged).
        var burst = new List<PlayHistoryEvent>
        {
            new() { TrackId = Song.Id, Title = "A", Artist = "B", PlayedAtUtc = at.AddSeconds(-10) },
            new() { TrackId = Song.Id, Title = "A", Artist = "B", PlayedAtUtc = at },
        };
        var report = ListeningReportBuilder.Build(burst, new PlayEventResolver(new[] { Song }), ListeningPeriod.AllTime, Now);
        Assert.Equal(1, report.Plays);
        Assert.Equal(1, report.LoggedShortPlays);
    }

    // Before the fix: All devices 12 plays, This computer 12, the phone 12.
    [AvaloniaFact]
    public void StatisticsPage_AllDevices_IsThisComputerPlusThePhone()
    {
        var library = new FakeLibraryService();
        library.TrackList.Add(Song);
        var vm = new StatisticsViewModel(library, new StatisticsNumbersTests.History(TwoDevicesAtOnce(DateTime.Now)))
        {
            OwnDeviceIds = () => Array.Empty<string>(),
        };
        vm.Period = ListeningPeriod.Last7Days;
        StatisticsNumbersTests.Refresh(vm);
        var all = vm.PlaysText;

        vm.DeviceOptions.Single(o => o.Name == "This computer").IsSelected = true;
        StatisticsNumbersTests.Refresh(vm);
        var here = vm.PlaysText;
        vm.DeviceOptions.Single(o => !o.IsAll && o.Name != "This computer").IsSelected = true;
        StatisticsNumbersTests.Refresh(vm);
        var phone = vm.PlaysText;

        Assert.Equal(("24", "12", "12"), (all, here, phone));
    }
}
