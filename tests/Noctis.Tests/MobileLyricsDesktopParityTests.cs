using Noctis.Helpers;
using Noctis.Mobile.ViewModels;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The phone's lyrics page brought level with the desktop's (12-14): the lyrics clock holds at a
/// seek's target (a tapped line lights at once; Play after a pause never steps back to the line
/// above: desktop 7a15c6d0 / 5370009e, shared LyricsSeekFloor), the list leads into the next
/// word-timed line (LyricsTimeline.Lead, desktop 83ffbf85), Repeat One keeps the lyrics on the
/// page (desktop e91d9cc3).
/// </summary>
public class MobileLyricsDesktopParityTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    public MobileLyricsDesktopParityTests(ITestOutputHelper o) => _o = o;
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    // Plain lines two seconds apart.
    private const string Lrc = "[00:01.00]one\n[00:03.00]two\n[00:05.00]three\n[00:07.00]four";

    private static Track NewTrack(string name) =>
        new() { Id = Guid.NewGuid(), Title = name, FilePath = $"content://x/{name}", Duration = TimeSpan.FromSeconds(60) };

    private (LyricsPageViewModel Vm, NowPlayingViewModel Np, FakeAudioPlayer Player) Make(ITrackFileAccess files,
        Func<Func<LoadedLyrics>, Task<LoadedLyrics>>? runBackground = null)
    {
        var player = new FakeAudioPlayer();
        var persistence = new PersistenceService(_root);
        var np = new NowPlayingViewModel(player, new FakeLibraryService(), persistence, marshal: a => a());
        var vm = new LyricsPageViewModel(player, np, files, persistence, runBackground ?? (work => Task.FromResult(work())));
        return (vm, np, player);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(15);
        Assert.True(condition());
    }

    /// <summary>A tapped line lights at once and stays lit: with 300 ms of output latency the
    /// clock used to restart 300 ms before the line, which lit the line above first.</summary>
    [Fact]
    public async Task ATappedLine_LightsAtOnce_NotTheLineAboveFirst()
    {
        var files = new FakeTrackFiles { Sidecars = { [".lrc"] = Lrc } };
        var (vm, np, player) = Make(files);
        player.OutputLatency = TimeSpan.FromMilliseconds(300);
        np.PlayTracks(new[] { NewTrack("a") }, 0);
        await WaitForAsync(() => vm.HasLyrics);
        player.RaisePositionChanged(TimeSpan.FromSeconds(1.5));
        vm.OnFrame(LyricsPageViewModel.NowMs());
        Assert.Equal(0, vm.ActiveLineIndex);

        vm.SeekToLineCommand.Execute(vm.Lines[2]);
        Assert.Equal(TimeSpan.FromSeconds(5), player.Seeks[^1]);
        var t0 = LyricsPageViewModel.NowMs();
        for (var f = 0; f < 40; f++)                       // 40 frames of 16 ms
        {
            vm.OnFrame(t0 + f * 16);
            Assert.Equal(2, vm.ActiveLineIndex);
        }
    }

    /// <summary>Play after a pause right at a line's start: the paused page showed the line, and
    /// the clock restarting the latency behind it used to light the line above for that long.</summary>
    [Fact]
    public async Task PlayAfterAPause_NeverStepsBackToTheLineAbove()
    {
        var files = new FakeTrackFiles { Sidecars = { [".lrc"] = Lrc } };
        var (vm, np, player) = Make(files);
        player.OutputLatency = TimeSpan.FromMilliseconds(300);
        np.PlayTracks(new[] { NewTrack("a") }, 0);
        await WaitForAsync(() => vm.HasLyrics);

        np.TogglePlayPauseCommand.Execute(null);             // pause
        Assert.False(np.IsPlaying);
        player.RaisePositionChanged(TimeSpan.FromSeconds(5.0));
        Assert.Equal(2, vm.ActiveLineIndex);                 // paused: the raw position

        np.TogglePlayPauseCommand.Execute(null);             // play
        Assert.True(np.IsPlaying);
        var t0 = LyricsPageViewModel.NowMs();
        for (var f = 0; f < 40; f++)
        {
            vm.OnFrame(t0 + f * 16);
            Assert.Equal(2, vm.ActiveLineIndex);
        }
        Assert.True(vm.LastAudibleMs > 5000, $"the clock ran on past the pause point ({vm.LastAudibleMs:0} ms)");
    }

    /// <summary>The desktop's scroll lead: once the sung line's words are done, the list sets off
    /// for the next word-timed line <see cref="LineMotion.ScrollLeadMs"/> before its first word,
    /// that line comes into focus (full opacity, sharp, words reset to unsung) and the line still
    /// active steps back.</summary>
    [Fact]
    public async Task TheListLeadsIntoTheNextWordTimedLine_AsOnTheDesktop()
    {
        var files = new FakeTrackFiles { Sidecars = { [".ttml"] = MobileLyricsViewModelTests.IssueTtml } };
        var (vm, np, player) = Make(files);
        np.PlayTracks(new[] { NewTrack("a") }, 0);
        await WaitForAsync(() => vm.HasLyrics);
        void At(double seconds)
        {
            player.RaisePositionChanged(TimeSpan.FromSeconds(seconds));
            vm.OnFrame(seconds * 1000);
        }

        At(3.0);                                             // line 0 (1.0-4.0 s) being sung
        Assert.Equal(0, vm.ActiveLineIndex);
        Assert.Equal(0, vm.ScrollLineIndex);
        Assert.False(vm.Lines[1].IsLeading);

        At(4.25);                                            // sung out; line 1 starts at 5.0
        Assert.Equal(0, vm.ActiveLineIndex);
        Assert.Equal(1, vm.ScrollLineIndex);
        Assert.True(vm.Lines[1].IsLeading);
        Assert.True(vm.Lines[1].IsSweepFocused);
        Assert.Equal(1.0, vm.Lines[1].LineOpacity);
        Assert.Equal(0, vm.Lines[1].BlurRadius);
        Assert.True(vm.Lines[0].LineOpacity < 1.0);

        At(5.2);
        Assert.Equal(1, vm.ActiveLineIndex);
        Assert.Equal(1, vm.ScrollLineIndex);
        Assert.False(vm.Lines[1].IsLeading);
    }

    /// <summary>Repeat One: the song starting over keeps its lyrics on the page, the same lines,
    /// with no second read (desktop e91d9cc3).</summary>
    [Fact]
    public async Task RepeatOne_KeepsTheLyricsOnThePage()
    {
        var files = new FakeTrackFiles { Sidecars = { [".lrc"] = Lrc } };
        var (vm, np, player) = Make(files);
        np.PlayTracks(new[] { NewTrack("a"), NewTrack("b") }, 0);
        await WaitForAsync(() => vm.HasLyrics);
        np.CycleRepeatCommand.Execute(null);
        np.CycleRepeatCommand.Execute(null);
        Assert.True(np.IsRepeatOne);
        var first = vm.Lines[0];
        var reads = files.SidecarReads;
        var cleared = false;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.HasLyrics) && !vm.HasLyrics) cleared = true; };

        player.RaiseTrackEnded();

        Assert.Equal("a", np.CurrentTrack!.Title);
        Assert.False(cleared);
        Assert.Same(first, vm.Lines[0]);
        Assert.Equal(reads, files.SidecarReads);
    }
}
