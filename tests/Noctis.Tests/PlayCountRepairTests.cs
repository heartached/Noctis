using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The one-time repair of counts a sync with another computer left short (12-13,
/// <see cref="PlayCountRepair"/>): a song played on both computers between two syncs counted one
/// of the two plays before 12-13, while both are in the log.
/// </summary>
public sealed class PlayCountRepairTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "count-repair-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class Log(List<PlayHistoryEvent> events) : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => events;
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static readonly DateTime Start = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary><paramref name="here"/> plays of this computer, then <paramref name="other"/> from another one.</summary>
    private static IEnumerable<PlayHistoryEvent> Plays(Track t, int here, int other) =>
        Enumerable.Range(0, here + other).Select(i => new PlayHistoryEvent
        {
            Id = Guid.NewGuid(),
            TrackId = t.Id,
            Title = t.Title,
            PlayedAtUtc = Start.AddHours(i),
            Device = i < here ? null : "other-pc",
        });

    private static Task Inline(Action a) { a(); return Task.CompletedTask; }

    [Fact]
    public async Task ACountBelowItsLoggedPlays_IsRaisedToThem_OnceAndNeverLowered()
    {
        var shortOne = new Track { Title = "Short", PlayCount = 6 };
        var based = new Track { Title = "Imported", PlayCount = 50 };
        var localOnly = new Track { Title = "Reset here", PlayCount = 0 };
        var mostlyLocal = new Track { Title = "Reset, one synced", PlayCount = 0 };
        var library = new FakeLibraryService();
        library.TrackList.AddRange(new[] { shortOne, based, localOnly, mostlyLocal });
        var events = Plays(shortOne, 4, 3)        // 7 logged, count 6
            .Concat(Plays(based, 5, 2))           // 7 logged, count 50 (an imported base)
            .Concat(Plays(localOnly, 7, 0))       // reset to 0 here: its plays never synced
            .Concat(Plays(mostlyLocal, 6, 1))     // reset to 0, one play from the other computer
            .ToList();
        var duplicate = events[0];
        events.Add(new PlayHistoryEvent { Id = duplicate.Id, TrackId = duplicate.TrackId, PlayedAtUtc = duplicate.PlayedAtUtc });
        var persistence = new PersistenceService(_dir);

        var raised = await PlayCountRepair.RunOnceAsync(library, new Log(events), persistence, Inline);

        Assert.Equal(2, raised);
        Assert.Equal(7, shortOne.PlayCount);
        Assert.Equal(Start.AddHours(6), shortOne.LastPlayed);
        Assert.Equal(50, based.PlayCount);
        Assert.Equal(0, localOnly.PlayCount);
        Assert.Equal(1, mostlyLocal.PlayCount); // by at most its plays from other devices
        Assert.Equal(PlayCountRepair.Version, (await persistence.LoadSettingsAsync()).PlayCountRepairVersion);

        // Once: a later shortfall (a reset) is left alone.
        shortOne.PlayCount = 0;
        Assert.Equal(0, await PlayCountRepair.RunOnceAsync(library, new Log(events), persistence, Inline));
        Assert.Equal(0, shortOne.PlayCount);
    }

    [Fact]
    public async Task AnEmptyLibraryOrLog_DoesNotUseUpTheRun()
    {
        var persistence = new PersistenceService(_dir);
        var song = new Track { Title = "Song", PlayCount = 1 };
        var events = Plays(song, 1, 2).ToList();

        Assert.Equal(0, await PlayCountRepair.RunOnceAsync(new FakeLibraryService(), new Log(events), persistence, Inline));
        var library = new FakeLibraryService();
        library.TrackList.Add(song);
        Assert.Equal(0, await PlayCountRepair.RunOnceAsync(library, new Log(new List<PlayHistoryEvent>()), persistence, Inline));
        Assert.Equal(0, (await persistence.LoadSettingsAsync()).PlayCountRepairVersion);

        Assert.Equal(1, await PlayCountRepair.RunOnceAsync(library, new Log(events), persistence, Inline));
        Assert.Equal(3, song.PlayCount);
    }
}
