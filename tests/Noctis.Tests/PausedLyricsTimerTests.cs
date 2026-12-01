using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #283 (idle cost on the lyrics page): a song change while paused, the page opening on a
/// paused song, and the app starting with the last song loaded all start the line timer without
/// asking whether anything plays. Its tick does nothing then (lines only move while playing), but
/// it kept waking the UI thread ten times a second for as long as the player stayed paused. The
/// tick now parks the timer when nothing plays; play starts it again.
/// </summary>
public class PausedLyricsTimerTests
{
    private static DispatcherTimer Timer(LyricsViewModel vm) =>
        (DispatcherTimer)typeof(LyricsViewModel).GetField("_lyricsSyncTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;

    private static async Task Pump(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task SongLoadedWhilePaused_TimerStopsAtItsFirstTick_PlayStartsIt()
    {
        using var l = await LongLyricsWindowTests.LoadSidecar(LongLyricsWindowTests.BookLrc(40));
        var vm = l.Vm;
        var player = l.Player;
        player.State = PlaybackState.Paused;
        // As a song change while paused leaves it (LyricsViewModel's TrackStarted path).
        Timer(vm).Start();

        await Pump(350);
        Assert.False(Timer(vm).IsEnabled);

        player.State = PlaybackState.Playing;
        Assert.True(Timer(vm).IsEnabled);
        await Pump(250);
        Assert.True(Timer(vm).IsEnabled);
    }
}
