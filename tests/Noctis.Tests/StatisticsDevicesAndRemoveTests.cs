using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-02 (Mistery, Duckyvictus): Statistics per device or for all devices, and removing
/// plays (one, a day, the whole list). Every figure follows the device choice because the page's
/// events are filtered once where a refresh loads them; a removed play is gone from the log, its
/// song's count and every figure.
/// </summary>
public class StatisticsDevicesAndRemoveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "stats-devices-" + Guid.NewGuid().ToString("N"));
    private readonly FakeLibraryService _library = new();
    private readonly PlayHistoryService _log;
    private readonly Track _mine = new() { Title = "Mine", Artist = "Here Artist", Album = "A" };
    private readonly Track _theirs = new() { Title = "Theirs", Artist = "Other PC Artist", Album = "B" };
    private readonly Track _phone = new() { Title = "Pocket", Artist = "Phone Artist", Album = "C" };

    public StatisticsDevicesAndRemoveTests()
    {
        _log = new PlayHistoryService(Path.Combine(_dir, "play_history.json"));
        _library.TrackList.AddRange(new[] { _mine, _theirs, _phone });
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private StatisticsViewModel Page()
    {
        // Noon today (yesterday before noon): every "hours ago" play below lands on one local day.
        var now = DateTime.Today.AddHours(12).ToUniversalTime();
        if (now > DateTime.UtcNow) now = now.AddDays(-1);
        Play(_mine, now.AddHours(-1), null, 3);
        Play(_mine, now.AddDays(-1), "desktop-a", 1);      // this computer's, sent back by the other one
        Play(_theirs, now.AddHours(-2), "desktop-b", 2);
        Play(_phone, now.AddHours(-3), "phone-1", 4);
        _log.NameDevices(new Dictionary<string, string> { ["desktop-b"] = "PC B", ["phone-1"] = "Galaxy" });
        return new StatisticsViewModel(_library, _log) { OwnDeviceIds = () => new[] { "desktop-a" }, Period = ListeningPeriod.AllTime };
    }

    private void Play(Track t, DateTime at, string? device, int times)
    {
        for (var i = 0; i < times; i++)
        {
            _log.RecordPlay(t, at.AddMinutes(-i), device);
            t.PlayCount++;
            t.LastPlayed = t.LastPlayed is { } l && l > at ? l : at;
        }
    }

    private static void Run(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void AllDevices_IsTheDefault_AndEachDeviceAloneCountsOnlyItsPlays()
    {
        var vm = Page();
        Run(vm.RefreshAsync());

        Assert.True(vm.HasDeviceChoice);
        Assert.Equal(new[] { "All devices", "This computer", "Galaxy", "PC B" }, vm.DeviceOptions.Select(o => o.Name));
        Assert.True(vm.DeviceOptions[0].IsSelected);
        Assert.Equal("10", vm.PlaysText);
        Assert.Equal(10, vm.RecentPlayCount);
        // Each row says which device logged it (lead review 12-05).
        var rows = vm.HistoryFeed.OfType<StatsPlayRow>().ToList();
        Assert.All(rows.Where(r => r.Title == "Pocket"), r => Assert.Equal("Galaxy", r.DeviceText));
        Assert.All(rows.Where(r => r.Title == "Theirs"), r => Assert.Equal("PC B", r.DeviceText));
        Assert.All(rows.Where(r => r.Title == "Mine"), r => Assert.Equal("This computer", r.DeviceText)); // own id too

        // The phone alone: its plays in every figure and in the play history.
        var phone = vm.DeviceOptions.Single(o => o.Name == "Galaxy");
        phone.IsSelected = true;
        Run(vm.RefreshAsync());
        Assert.Equal("4", vm.PlaysText);
        Assert.Equal(4, vm.RecentPlayCount);
        Assert.Equal(new[] { "Phone Artist" }, vm.TopArtists.Select(a => a.Name));
        Assert.All(vm.HistoryFeed.OfType<StatsPlayRow>(), r => Assert.Equal("Pocket", r.Title));
        Assert.All(vm.HistoryFeed.OfType<StatsPlayRow>(), r => Assert.False(r.HasDeviceText)); // one device chosen: no label
        Assert.True(vm.DeviceOptions.Single(o => o.Name == "Galaxy").IsSelected);

        // This computer: its own plays, and those another computer sent back under its id.
        vm.DeviceOptions.Single(o => o.Name == "This computer").IsSelected = true;
        Run(vm.RefreshAsync());
        Assert.Equal("4", vm.PlaysText);
        Assert.Equal(new[] { "Here Artist" }, vm.TopArtists.Select(a => a.Name));

        vm.DeviceOptions[0].IsSelected = true;
        Run(vm.RefreshAsync());
        Assert.Equal("10", vm.PlaysText);
    }

    [AvaloniaFact]
    public void PlaysFromOneDeviceOnly_ShowNoDevicePill()
    {
        _log.RecordPlay(_mine, DateTime.UtcNow.AddHours(-1));
        var vm = new StatisticsViewModel(_library, _log) { OwnDeviceIds = () => Array.Empty<string>() };
        Run(vm.RefreshAsync());
        Assert.False(vm.HasDeviceChoice);
        Assert.False(Assert.Single(vm.HistoryFeed.OfType<StatsPlayRow>()).HasDeviceText); // today's rows, unchanged
    }

    [AvaloniaFact]
    public void RemovingAPlay_TakesItOutOfTheLog_TheSongsCount_AndEveryFigure()
    {
        var vm = Page();
        Run(vm.RefreshAsync());
        var row = vm.HistoryFeed.OfType<StatsPlayRow>().First(r => r.Title == "Theirs");
        var before = _theirs.PlayCount;

        Run(vm.RemovePlayCommand.ExecuteAsync(row));

        Assert.DoesNotContain(_log.Events, e => e.Id == row.PlayId);
        Assert.Contains(_log.RemovedPlays, r => r.Id == row.PlayId);   // remembered, so it travels
        Assert.Equal(before - 1, _theirs.PlayCount);
        Assert.Equal("9", vm.PlaysText);
        Assert.Equal(9, vm.RecentPlayCount);
        Assert.DoesNotContain(vm.HistoryFeed.OfType<StatsPlayRow>(), r => r.PlayId == row.PlayId);
        // The Wrap reads the same log: the play is gone from it too.
        var year = DateTime.Now.Year;
        var tracks = _library.TrackList.ToDictionary(t => t.Id);
        Assert.Equal(_log.Events.Count(e => e.PlayedAtUtc.ToLocalTime().Year == year), WrapStatsBuilder.Build(_log.Events, tracks, year).TotalPlays);
    }

    [AvaloniaFact]
    public void RemovingADay_RemovesThatDaysPlays_OfTheChosenDevice()
    {
        var vm = Page();
        Run(vm.RefreshAsync());
        vm.DeviceOptions.Single(o => o.Name == "This computer").IsSelected = true;
        Run(vm.RefreshAsync());
        var yesterday = vm.HistoryFeed.OfType<StatsDayHeader>().Single(d => d.PlayIds.Count == 1);

        Run(vm.RemoveDayCommand.ExecuteAsync(yesterday));

        Assert.Equal(9, _log.Events.Count);
        Assert.Equal(3, _mine.PlayCount);
        Assert.Equal("3", vm.PlaysText);
    }

    [AvaloniaFact]
    public void ClearHistory_AsksFirst_ThenRemovesEveryPlayInTheList()
    {
        var vm = Page();
        Run(vm.RefreshAsync());
        Views.ConfirmationRequest? asked = null;
        var answer = false;
        vm.ConfirmClearHistory = r => { asked = r; return Task.FromResult(answer); };

        Run(vm.ClearHistoryCommand.ExecuteAsync(null));
        Assert.NotNull(asked);
        Assert.Equal("Clear play history?", asked!.Title);
        Assert.Equal(new[] { "10 plays" }, asked.Details);
        Assert.Equal(10, _log.Events.Count);                // cancelled: nothing went

        answer = true;
        Run(vm.ClearHistoryCommand.ExecuteAsync(null));

        Assert.Empty(_log.Events);
        Assert.Equal(10, _log.RemovedPlays.Count);
        Assert.All(new[] { _mine, _theirs, _phone }, t => Assert.Equal((0, (DateTime?)null), (t.PlayCount, t.LastPlayed)));
        Assert.False(vm.HasPlayHistory);
        Assert.False(vm.HasDeviceChoice);
    }
}
