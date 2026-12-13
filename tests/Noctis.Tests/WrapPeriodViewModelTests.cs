using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The Wrap dialog's period pickers (Discord 12-05): a kind (Week … All time), then any period
/// of it that has plays, with previous / next; the comparison and the share card follow the
/// period. "Today" is pinned to Dec 5 2026 for a user who started in September.
/// </summary>
[Collection("Localization")]
public class WrapPeriodViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"wrap_period_vm_{Guid.NewGuid():N}");
    private string ArchiveFile => Path.Combine(_dir, "wrap_archive.json");

    public WrapPeriodViewModelTests()
    {
        Directory.CreateDirectory(_dir);
        Loc.Instance.SetCulture("en");
    }

    public void Dispose()
    {
        Loc.Instance.SetCulture("en");
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static readonly DateTime Today = new(2026, 12, 5);

    private sealed class History : IPlayHistoryService
    {
        public History(IReadOnlyList<PlayHistoryEvent> events) => Events = events;
        public IReadOnlyList<PlayHistoryEvent> Events { get; }
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private static PlayHistoryEvent Play(Track t, int y, int m, int d, int h = 12) => new()
    {
        TrackId = t.Id, Title = t.Title, Artist = t.Artist,
        PlayedAtUtc = new DateTime(y, m, d, h, 0, 0, DateTimeKind.Local).ToUniversalTime(),
    };

    /// <summary>Plays in September, November and December 2026 (none in October).</summary>
    private static (FakeLibraryService Library, List<PlayHistoryEvent> Events) SinceSeptember()
    {
        var lib = new FakeLibraryService();
        var t = new Track
        {
            Id = Guid.NewGuid(), Title = "Song", Artist = "Artist", Album = "Album", AlbumArtist = "Artist",
            AlbumId = Track.ComputeAlbumId("Artist", "Album"), Duration = TimeSpan.FromMinutes(3), FilePath = "A:/a.flac",
        };
        lib.TrackList.Add(t);
        var events = new List<PlayHistoryEvent>
        {
            Play(t, 2026, 9, 14), Play(t, 2026, 9, 15), Play(t, 2026, 9, 30),
            Play(t, 2026, 11, 2), Play(t, 2026, 11, 3),
            Play(t, 2026, 12, 1), Play(t, 2026, 12, 2), Play(t, 2026, 12, 3),
        };
        return (lib, events);
    }

    private WrapViewModel Open(List<PlayHistoryEvent> events, FakeLibraryService lib, DateTime? today = null)
    {
        var vm = new WrapViewModel(new History(events), lib, new WrapArchiveService(ArchiveFile), _ => null, today ?? Today);
        Assert.True(PumpUntil(() => vm.Loading.IsCompleted && !vm.IsLoading));
        return vm;
    }

    private static void Pick(WrapViewModel vm, WrapPeriodKind kind)
    {
        vm.SelectedKind = vm.Kinds.Single(k => k.Kind == kind);
        Assert.True(PumpUntil(() => vm.Loading.IsCompleted && !vm.IsLoading));
    }

    private static void Settle(WrapViewModel vm) => Assert.True(PumpUntil(() => vm.Loading.IsCompleted && !vm.IsLoading));

    [AvaloniaFact]
    public void Kinds_AreTheSixAskedFor_AndItOpensOnThisYear()
    {
        var (lib, events) = SinceSeptember();
        var vm = Open(events, lib);
        Assert.Equal(new[] { "Week", "Month", "Quarter", "Half year", "Year", "All time" }, vm.Kinds.Select(k => k.Name));
        Assert.Equal(WrapPeriodKind.Year, vm.SelectedKind.Kind);
        Assert.Equal(new WrapPeriod(WrapPeriodKind.Year, new DateTime(2026, 1, 1)), vm.SelectedPeriod);
        Assert.Equal("2026", vm.PeriodLabel);
        Assert.Equal(8, vm.Stats.TotalPlays);
        vm.Dispose();
    }

    /// <summary>Mapletic's example: September, November, December. Only months with plays are
    /// listed (no October), newest first; the arrows walk through them.</summary>
    [AvaloniaFact]
    public void Months_ListThoseWithPlays_AndTheArrowsWalkThem()
    {
        var (lib, events) = SinceSeptember();
        var vm = Open(events, lib);
        Pick(vm, WrapPeriodKind.Month);

        Assert.Equal(new[] { "December 2026", "November 2026", "September 2026" }, vm.Periods.Select(p => p.Label));
        Assert.Equal("December 2026", vm.PeriodLabel);
        Assert.False(vm.NextPeriodCommand.CanExecute(null));
        Assert.True(vm.PreviousPeriodCommand.CanExecute(null));

        vm.PreviousPeriodCommand.Execute(null);
        Settle(vm);
        Assert.Equal("November 2026", vm.PeriodLabel);
        Assert.Equal(2, vm.Stats.TotalPlays);

        vm.PreviousPeriodCommand.Execute(null);
        Settle(vm);
        Assert.Equal("September 2026", vm.PeriodLabel);
        Assert.Equal(3, vm.Stats.TotalPlays);
        Assert.False(vm.PreviousPeriodCommand.CanExecute(null));
        Assert.True(vm.NextPeriodCommand.CanExecute(null));

        // The share card and the file follow the period.
        Assert.Equal("September 2026", vm.BuildCardSpec().PeriodLabel);
        Assert.Equal(3, vm.BuildCardSpec().TotalPlays);
        Assert.Equal("Noctis Wrap September 2026.png", vm.SuggestedFileName);
        vm.Dispose();
    }

    /// <summary>The change chip compares with the period before, of the same kind: December so
    /// far against the same days of November.</summary>
    [AvaloniaFact]
    public void Comparison_IsWithThePreviousPeriodOfTheSameKind()
    {
        var (lib, events) = SinceSeptember();
        var vm = Open(events, lib);
        Pick(vm, WrapPeriodKind.Month);

        Assert.Equal(new DateTime(2026, 11, 1), vm.Stats.Previous!.Start);
        Assert.Equal(new DateTime(2026, 11, 6), vm.Stats.Previous.End);
        Assert.Equal(2, vm.Stats.Previous.Plays);
        Assert.Equal("+50% vs Nov 1 – Nov 5", vm.PlaysDeltaText);

        // A finished week against the whole week before it (the log reaches back to it).
        vm.SelectedPeriod = WrapPeriod.Containing(WrapPeriodKind.Week, new DateTime(2026, 9, 30), WrapPeriod.FirstDayOfWeek);
        Settle(vm);
        Assert.Equal(WrapPeriodKind.Week, vm.SelectedKind.Kind);
        Assert.Equal(vm.SelectedPeriod.Previous.Start, vm.Stats.Previous?.Start);
        Assert.Equal(vm.SelectedPeriod.Start, vm.Stats.Previous?.End);
        vm.Dispose();
    }

    /// <summary>Changing the kind keeps the place in time: September's month becomes its first
    /// week with plays, then that week's quarter, its half.</summary>
    [AvaloniaFact]
    public void ChangingTheKind_KeepsThePlaceInTime()
    {
        var (lib, events) = SinceSeptember();
        var vm = Open(events, lib);
        vm.SelectedPeriod = new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 9, 1));
        Settle(vm);
        Assert.Equal("September 2026", vm.PeriodLabel);

        Pick(vm, WrapPeriodKind.Week);
        // Sep 1's week has no plays: the nearest that does, Sep 14's.
        var firstWeek = WrapPeriod.Containing(WrapPeriodKind.Week, new DateTime(2026, 9, 14), WrapPeriod.FirstDayOfWeek);
        Assert.Equal(firstWeek, vm.SelectedPeriod);
        Assert.Contains(vm.Periods, o => o.Period == firstWeek);

        Pick(vm, WrapPeriodKind.Quarter);
        Assert.Equal(new DateTime(2026, 7, 1), vm.SelectedPeriod.Start);
        Assert.Equal(new[] { new DateTime(2026, 10, 1), new DateTime(2026, 7, 1) }, vm.Periods.Select(p => p.Period.Start));

        Pick(vm, WrapPeriodKind.HalfYear);
        Assert.Equal("Second half of 2026", vm.PeriodLabel);
        Assert.Single(vm.Periods);
        vm.Dispose();
    }

    [AvaloniaFact]
    public void AllTime_IsOnePeriod_FromTheFirstPlay()
    {
        var (lib, events) = SinceSeptember();
        var vm = Open(events, lib);
        Pick(vm, WrapPeriodKind.AllTime);
        Assert.False(vm.HasPeriodChoice);
        Assert.False(vm.PreviousPeriodCommand.CanExecute(null));
        Assert.Equal("All time", vm.PeriodLabel);
        Assert.Equal(8, vm.Stats.TotalPlays);
        Assert.Contains("Recorded since Sep 14", vm.CoverageText);
        Assert.Equal(string.Empty, vm.PlaysDeltaText);
        vm.Dispose();
    }

    /// <summary>A running week without plays yet is offered (it is "now") and says so; no
    /// numbers, no card.</summary>
    [AvaloniaFact]
    public void AWeekWithoutPlays_ShowsTheEmptyState()
    {
        var (lib, events) = SinceSeptember();
        var vm = Open(events, lib, today: new DateTime(2026, 12, 20));
        Pick(vm, WrapPeriodKind.Week);
        Assert.Equal(WrapPeriod.Containing(WrapPeriodKind.Week, new DateTime(2026, 12, 20), WrapPeriod.FirstDayOfWeek), vm.SelectedPeriod);
        Assert.False(vm.HasData);
        Assert.True(vm.ShowEmpty);
        Assert.Null(vm.Preview);
        vm.Dispose();
    }

    /// <summary>"Every month recorded": once 2026 is over its months are saved, and still open
    /// after the capped play log no longer holds them.</summary>
    [AvaloniaFact]
    public void PastYearMonths_StayOpen_AfterTheLogLosesThem()
    {
        var (lib, events) = SinceSeptember();
        var nextYear = new DateTime(2027, 1, 10);
        var vm = Open(events, lib, nextYear);
        vm.Dispose();

        // The log now holds 2027 only.
        var trimmed = new List<PlayHistoryEvent> { Play(lib.TrackList[0], 2027, 1, 4) };
        vm = Open(trimmed, lib, nextYear);
        Pick(vm, WrapPeriodKind.Month);
        Assert.Equal(new[] { "January 2027", "December 2026", "November 2026", "September 2026" }, vm.Periods.Select(p => p.Label));

        vm.SelectedPeriod = new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 9, 1));
        Settle(vm);
        Assert.Equal(3, vm.Stats.TotalPlays);
        Assert.Equal("September 2026", vm.PeriodLabel);
        Assert.Contains("Recorded since Sep 14", vm.CoverageText); // the log began inside September

        Pick(vm, WrapPeriodKind.Quarter);
        Assert.Equal(new DateTime(2026, 7, 1), vm.SelectedPeriod.Start);
        Assert.Equal(3, vm.Stats.TotalPlays);
        vm.Dispose();
    }

    /// <summary>12-13: a week stays open, with the same numbers, after the capped play log trims
    /// its plays (the trimmed days are saved, as MainWindowViewModel does on PlaysTrimmed).</summary>
    [AvaloniaFact]
    public void PastWeeks_StayOpen_AfterTheCappedLogTrimsThem()
    {
        var (lib, events) = SinceSeptember();
        var song = lib.TrackList[0];
        var byId = lib.TrackList.ToDictionary(t => t.Id);
        var archive = new WrapArchiveService(ArchiveFile);
        var log = new PlayHistoryService(Path.Combine(_dir, "play_history.json"), maxEvents: events.Count);
        log.PlaysTrimmed += (before, count) =>
            archive.ArchiveDays(before, byId, archive.MissingDays(before.Take(count).Select(e => e.PlayedAtUtc.ToLocalTime().Date)));
        foreach (var e in events) log.RecordPlay(song, e.PlayedAtUtc);
        var september = WrapPeriod.Containing(WrapPeriodKind.Week, new DateTime(2026, 9, 14), WrapPeriod.FirstDayOfWeek);

        var vm = new WrapViewModel(log, lib, archive, _ => null, Today);
        Settle(vm);
        vm.SelectedPeriod = september;
        Settle(vm);
        var before = (vm.PeriodLabel, vm.Stats.TotalPlays, vm.Stats.TotalMinutes, vm.TopTracks.Single().Plays);
        var weeks = vm.Periods.Select(o => o.Period).ToList();
        vm.Dispose();
        Assert.Equal(2, before.TotalPlays);

        // Three plays on Dec 4 push September out of the capped log.
        for (var h = 13; h <= 15; h++) log.RecordPlay(song, new DateTime(2026, 12, 4, h, 0, 0, DateTimeKind.Local).ToUniversalTime());
        Assert.Equal(11, log.Events[0].PlayedAtUtc.ToLocalTime().Month);

        vm = new WrapViewModel(log, lib, new WrapArchiveService(ArchiveFile), _ => null, Today);
        Settle(vm);
        Pick(vm, WrapPeriodKind.Week);
        Assert.Contains(vm.Periods, o => o.Period == september);
        Assert.True(weeks.All(w => vm.Periods.Any(o => o.Period == w)));
        vm.SelectedPeriod = september;
        Settle(vm);
        Assert.Equal(before, (vm.PeriodLabel, vm.Stats.TotalPlays, vm.Stats.TotalMinutes, vm.TopTracks.Single().Plays));
        vm.Dispose();
    }
}
