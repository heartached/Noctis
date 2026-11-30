using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Where the player can stage, the gapless advance half a second before the end is a handoff
/// only once the next track is staged. It used to advance whether or not the prepare had
/// landed: after a failed or still-running prepare the next file opened cold over the last
/// half second of the current one, which was cut (engine harness 11-29, see
/// EndOfTrackHarnessTests.GaplessChain_VmStyleAdvance). An output that cannot stage at all
/// keeps the early advance (see ExclusiveEndHarnessTests).
/// </summary>
public class GaplessUnstagedAdvanceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-unstaged-" + Guid.NewGuid().ToString("N"));

    public GaplessUnstagedAdvanceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp folder */ }
    }

    private Track Song(int number)
    {
        var path = Path.Combine(_dir, $"{number:00}.flac");
        File.WriteAllBytes(path, new byte[] { 0 });
        return new Track
        {
            Id = Guid.NewGuid(), Title = "Song " + number, Artist = "A", Album = "B",
            AlbumId = Guid.NewGuid(), TrackNumber = number, FilePath = path, Duration = TimeSpan.FromMinutes(3)
        };
    }

    private static (FakeAudioPlayer Player, PlayerViewModel Vm) Start(bool stagesImmediately, params Track[] queue) =>
        Start(stagesImmediately, canStage: true, queue);

    private static (FakeAudioPlayer Player, PlayerViewModel Vm) Start(bool stagesImmediately, bool canStage, params Track[] queue)
    {
        var player = new FakeAudioPlayer { StagesImmediately = stagesImmediately, CanStageNext = canStage };
        var vm = new PlayerViewModel(
            player, new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        vm.ReplaceQueueAndPlay(queue, 0);
        Dispatcher.UIThread.RunJobs();
        typeof(PlayerViewModel)
            .GetField("_autoMixCommitGuardUntilUtc", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, DateTime.MinValue);
        return (player, vm);
    }

    [AvaloniaFact]
    public void UnstagedNext_DoesNotAdvanceEarly_TheNaturalEndDoes()
    {
        var a = Song(1);
        var b = Song(2);
        var (player, vm) = Start(stagesImmediately: false, a, b);
        var duration = TimeSpan.FromMinutes(3);

        Assert.False(vm.TryAdvanceForGapless(duration - TimeSpan.FromSeconds(6), duration));
        Assert.Contains(b.FilePath, player.PreparedPaths);

        // Inside the handoff lead, but nothing staged: no early (cutting) advance.
        Assert.False(vm.TryAdvanceForGapless(duration - TimeSpan.FromSeconds(0.3), duration));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(a.Id, vm.CurrentTrack?.Id);
        Assert.DoesNotContain(b.FilePath, player.PlayedPaths);

        // The track's real end moves the queue on, once.
        player.RaiseTrackEnded();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(b.Id, vm.CurrentTrack?.Id);
        Assert.Single(player.PlayedPaths, p => p == b.FilePath);
    }

    [AvaloniaFact]
    public void PrepareLandingLate_StillHandsOffBeforeTheEnd()
    {
        var a = Song(1);
        var b = Song(2);
        var (player, vm) = Start(stagesImmediately: false, a, b);
        var duration = TimeSpan.FromMinutes(3);

        Assert.False(vm.TryAdvanceForGapless(duration - TimeSpan.FromSeconds(6), duration));
        Assert.False(vm.TryAdvanceForGapless(duration - TimeSpan.FromSeconds(0.4), duration));

        player.StagesImmediately = true; // the prepare landed
        Assert.True(vm.TryAdvanceForGapless(duration - TimeSpan.FromSeconds(0.3), duration));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(b.Id, vm.CurrentTrack?.Id);
    }

    /// <summary>
    /// The mirror case: an output that cannot stage at all (Exclusive Mode) keeps the early
    /// advance. Its 1 s queue already holds the old tail when the next file opens behind it
    /// (exclusive harness 11-29 on a real endpoint: nothing lost, 12-16 ms of empty queue per
    /// seam); waiting for the natural end there was 0.7-1.3 s of silence per track.
    /// </summary>
    [AvaloniaFact]
    public void OutputThatCannotStage_KeepsTheEarlyAdvance()
    {
        var a = Song(1);
        var b = Song(2);
        var (player, vm) = Start(stagesImmediately: false, canStage: false, a, b);
        var duration = TimeSpan.FromMinutes(3);

        Assert.False(vm.TryAdvanceForGapless(duration - TimeSpan.FromSeconds(6), duration));
        Assert.True(vm.TryAdvanceForGapless(duration - TimeSpan.FromSeconds(0.3), duration));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(b.Id, vm.CurrentTrack?.Id);
        Assert.Single(player.PlayedPaths, p => p == b.FilePath);
    }

    /// <summary>
    /// ...but not inside the start guard, as before: a song shorter than it would otherwise be
    /// cut by the cold open of the next one.
    /// </summary>
    [AvaloniaFact]
    public void OutputThatCannotStage_NoEarlyAdvanceInsideTheStartGuard()
    {
        var a = Song(1);
        var b = Song(2);
        var (player, vm) = Start(stagesImmediately: false, canStage: false, a, b);
        typeof(PlayerViewModel)
            .GetField("_autoMixCommitGuardUntilUtc", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, DateTime.UtcNow.AddSeconds(2));
        var duration = TimeSpan.FromSeconds(1.5);

        Assert.False(vm.TryAdvanceForGapless(duration - TimeSpan.FromSeconds(0.3), duration));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(a.Id, vm.CurrentTrack?.Id);
        Assert.DoesNotContain(b.FilePath, player.PlayedPaths);
    }
}
