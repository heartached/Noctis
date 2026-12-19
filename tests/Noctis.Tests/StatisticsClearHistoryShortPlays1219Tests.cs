using System;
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
/// 12-19 Settings sweep: Play History's Clear history (All time, All devices: "clears everything")
/// removed only the plays the list shows. Plays the next one cut off within 30 seconds are left
/// out of every figure and list, so they stayed in the log; with their neighbours gone the last
/// of a burst had no next play any more, counted again, and the cleared page showed a play (the
/// owner's dev log, 10-09: 4,795 of 8,470 plays were such bursts). A day's x left that day's
/// cut-off plays the same way. Both now take the period's cut-off plays with them.
/// </summary>
public class StatisticsClearHistoryShortPlays1219Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "stats-clear-" + Guid.NewGuid().ToString("N"));
    private readonly FakeLibraryService _library = new();
    private readonly PlayHistoryService _log;
    private readonly Track _song = new() { Title = "Song", Artist = "Artist", Album = "A", Duration = TimeSpan.FromMinutes(3) };

    public StatisticsClearHistoryShortPlays1219Tests()
    {
        _log = new PlayHistoryService(Path.Combine(_dir, "play_history.json"));
        _library.TrackList.Add(_song);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static void Run(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>A play, a burst of two skipped within a second, a play right after: today.</summary>
    private StatisticsViewModel PageWithABurst()
    {
        var noon = DateTime.Today.AddHours(12).ToUniversalTime();
        if (noon > DateTime.UtcNow) noon = noon.AddDays(-1);
        _log.RecordPlay(_song, noon.AddMinutes(-10));
        _log.RecordPlay(_song, noon);
        _log.RecordPlay(_song, noon.AddSeconds(1));
        _log.RecordPlay(_song, noon.AddSeconds(2));
        _song.PlayCount = 4;
        return new StatisticsViewModel(_library, _log) { OwnDeviceIds = () => Array.Empty<string>(), Period = ListeningPeriod.AllTime };
    }

    // Before the fix: 2 of 4 plays went; the page then showed 1 play (the burst's last).
    [AvaloniaFact]
    public void ClearHistory_LeavesNoPlayBehind()
    {
        var vm = PageWithABurst();
        Run(vm.RefreshAsync());
        Assert.Equal("2", vm.PlaysText);
        vm.ConfirmClearHistory = _ => Task.FromResult(true);

        Run(vm.ClearHistoryCommand.ExecuteAsync(null));

        Assert.Empty(_log.Events);
        Assert.Equal(0, _song.PlayCount);
        Assert.Equal("0", vm.PlaysText);
        Assert.False(vm.HasPlayHistory);
    }

    // Before the fix: the day's x left the burst, whose last play then counted on that day.
    [AvaloniaFact]
    public void RemoveDay_TakesTheDaysCutOffPlaysToo()
    {
        var vm = PageWithABurst();
        Run(vm.RefreshAsync());
        var day = vm.HistoryFeed.OfType<StatsDayHeader>().Single();
        Assert.Equal("2 plays", day.CountText);

        Run(vm.RemoveDayCommand.ExecuteAsync(day));

        Assert.Empty(_log.Events);
        Assert.Empty(vm.HistoryFeed.OfType<StatsDayHeader>());
    }
}
