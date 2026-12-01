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

    // HEAD: Expected "1,500", Actual "1.5K", and the time listened read "3d 3h 0m" on the tab but
    // "75h 0m" on the page: two formatters for the same all-time figures (11-30). Both now use
    // the one duration format (days from a day up, as the tab had; lead review 11-30).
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
        Assert.Equal("3d 3h 0m", vm.TimeListened);
    }

    // Live dev app 11-30: the tab read "7265 Songs" and "1335 Albums" (ints bound as is) where
    // the page read "7,265" and "1,335"; and its pills said "475 Lossless · 3 Hi-Res Lossless ·
    // 5 Lossy" for 480 songs, Hi-Res counted inside Lossless as well. Both surfaces now show one
    // summary: grouped digits, and three quality tiers that add up to the library.
    [AvaloniaFact]
    public async Task LibraryBlock_IsThePagesOwn_WithTiersThatAddUp()
    {
        var seed = StatisticsRevampShotsTests.Build(1_234, 40, 12, hiRes: 3, lossy: 5, liked: 2, plays: 50, days: 20, playlists: 0);
        var vm = await Refreshed(seed.Library, seed.Events);
        var page = new StatisticsViewModel(seed.Library, new StatisticsNumbersTests.History(seed.Events));
        StatisticsNumbersTests.Refresh(page);

        Assert.Equal("1,234", vm.LibrarySummary.SongsText);
        Assert.Equal(page.LibrarySummary, vm.LibrarySummary);
        var q = vm.LibrarySummary.Quality;
        Assert.Equal((3, 1_226, 5), (q.HiRes, q.Lossless, q.Lossy));
        Assert.Equal(1_234, q.HiRes + q.Lossless + q.Lossy);
        Assert.Equal(1.0, q.HiResFraction + q.LosslessFraction + q.LossyFraction, 6);
        Assert.True(q.HiResFraction >= StatsQualitySplit.MinSegment / 1.1, "a tiny tier still shows");
        Assert.Equal("99.6% lossless", q.LosslessShareText);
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
