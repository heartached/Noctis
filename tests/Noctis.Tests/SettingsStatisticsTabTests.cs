using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 11-03 Settings audit: the Settings › Statistics tab's numbers agree with the Statistics page.
/// </summary>
public class SettingsStatisticsTabTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private async Task<SettingsViewModel> Refreshed(FakeLibraryService library, params PlayHistoryEvent[] log)
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), library, new StatisticsNumbersTests.History(log));
        var task = vm.RefreshLibraryStatsAsync();
        for (var i = 0; i < 500 && !task.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(2);
        }
        Dispatcher.UIThread.RunJobs();
        await task;
        return vm;
    }

    // HEAD: Expected "4:00", Actual "3:30": the tab averaged the logged plays (a play of a song
    // no longer in the library counts as 3.5 min), while the Statistics page's tile of the same
    // name shows the library's average (StatisticsNumbersTests.LibraryAvgLength_IsTheLibraryAverage).
    [AvaloniaFact]
    public async Task AvgTrackLength_IsTheLibraryAverage_LikeTheStatisticsPage()
    {
        var library = new FakeLibraryService();
        library.TrackList.Add(new Track { Title = "A", Artist = "X", Duration = TimeSpan.FromMinutes(2) });
        library.TrackList.Add(new Track { Title = "B", Artist = "X", Duration = TimeSpan.FromMinutes(6) });
        var gone = StatisticsNumbersTests.Play(Guid.NewGuid(), "Removed", "Nobody", DateTime.UtcNow.AddHours(-1));

        var vm = await Refreshed(library, gone);

        Assert.Equal("4:00", vm.AvgTrackLength);
    }

    // HEAD: Expected "1:15:00", Actual "15:00" (m\:ss drops the hours).
    [AvaloniaFact]
    public async Task AvgTrackLength_OverAnHour_KeepsTheHours()
    {
        var library = new FakeLibraryService();
        library.TrackList.Add(new Track { Title = "Mix", Artist = "DJ", Duration = TimeSpan.FromMinutes(75) });

        var vm = await Refreshed(library);

        Assert.Equal("1:15:00", vm.AvgTrackLength);
    }

    // HEAD: Expected "1,500", Actual "1.5K", and "3d 3h 0m" where the page says "75h 0m": the
    // tab had its own formatters for the same two all-time figures (11-30).
    [AvaloniaFact]
    public async Task PlaysAndTimeListened_ReadLikeTheStatisticsPage()
    {
        var library = new FakeLibraryService();
        var song = new Track { Title = "A", Artist = "X", Album = "Y", Duration = TimeSpan.FromMinutes(3) };
        library.TrackList.Add(song);
        var start = DateTime.UtcNow.AddDays(-200);
        var log = Enumerable.Range(0, 1500)
            .Select(i => StatisticsNumbersTests.Play(song.Id, "A", "X", start.AddHours(i * 3)))
            .ToArray();

        var vm = await Refreshed(library, log);
        var page = new StatisticsViewModel(library, new StatisticsNumbersTests.History(log)) { Period = ListeningPeriod.AllTime };
        StatisticsNumbersTests.Refresh(page);

        Assert.Equal("1,500", vm.TotalPlays);
        Assert.Equal(page.PlaysText, vm.TotalPlays);
        Assert.Equal(page.ListeningTimeText, vm.TimeListened);
    }

    [AvaloniaFact]
    public async Task EmptyLibrary_ReadsZero()
    {
        var vm = await Refreshed(new FakeLibraryService());

        Assert.Equal("0:00", vm.AvgTrackLength);
        Assert.Equal(0, vm.TotalSongs);
        Assert.Equal(0, vm.LosslessCount);
    }
}
