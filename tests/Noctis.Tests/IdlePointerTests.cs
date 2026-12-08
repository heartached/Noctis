using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>Discord 12-08: the pointer hides after 3 s at rest in full screen (lyrics page, Cover
/// Flow). The state alone, driven by a manual clock: no real waiting.</summary>
public class IdlePointerTests
{
    [Fact]
    public void Disabled_NeverHides_AndStartsNoTimer()
    {
        var p = new IdlePointer();
        Assert.Null(p.Activity(0, timerRunning: false));
        Assert.Null(p.Tick(10_000, held: false));
        Assert.False(p.IsHidden);
    }

    [Fact]
    public void Enabled_HidesAfterThreeSecondsAtRest()
    {
        var p = new IdlePointer();
        Assert.Equal(TimeSpan.FromSeconds(3), p.SetEnabled(true, 1_000));
        Assert.False(p.IsHidden);
        // Fired early (a timer is never exact): waits out the rest.
        Assert.Equal(TimeSpan.FromMilliseconds(500), p.Tick(3_500, held: false));
        Assert.False(p.IsHidden);
        Assert.Null(p.Tick(4_000, held: false));
        Assert.True(p.IsHidden);
        // Hidden: nothing more to time.
        Assert.Null(p.Tick(9_000, held: false));
    }

    [Fact]
    public void Movement_ShowsAtOnce_AndRestartsTheWait()
    {
        var p = new IdlePointer();
        p.SetEnabled(true, 0);
        p.Tick(3_000, held: false);
        Assert.True(p.IsHidden);
        // Hidden, no timer pending: shown, and a timer is asked for.
        Assert.Equal(TimeSpan.FromSeconds(3), p.Activity(5_000, timerRunning: false));
        Assert.False(p.IsHidden);
        // Moving on while the timer runs costs no restart; the pending tick sees the new time.
        Assert.Null(p.Activity(6_000, timerRunning: true));
        Assert.Equal(TimeSpan.FromSeconds(1), p.Tick(8_000, held: false));
        Assert.Null(p.Tick(9_000, held: false));
        Assert.True(p.IsHidden);
    }

    [Fact]
    public void Held_KeepsThePointer_AndTheWaitStartsAgainWhenLetGo()
    {
        var p = new IdlePointer();
        p.SetEnabled(true, 0);
        // A menu is open at the tick: stays, next look in another 3 s.
        Assert.Equal(TimeSpan.FromSeconds(3), p.Tick(3_000, held: true));
        Assert.Equal(TimeSpan.FromSeconds(3), p.Tick(6_000, held: true));
        Assert.False(p.IsHidden);
        // Closed: 3 s from the last held tick.
        Assert.Equal(TimeSpan.FromSeconds(2), p.Tick(7_000, held: false));
        Assert.Null(p.Tick(9_000, held: false));
        Assert.True(p.IsHidden);
    }

    [Fact]
    public void Disabling_ShowsAtOnce_AndEnablingAgainWaitsAFreshThreeSeconds()
    {
        var p = new IdlePointer();
        p.SetEnabled(true, 0);
        p.Tick(3_000, held: false);
        Assert.True(p.IsHidden);
        // Left full screen / the page, window inactive, setting off.
        Assert.Null(p.SetEnabled(false, 4_000));
        Assert.False(p.IsHidden);
        Assert.Null(p.Tick(10_000, held: false));
        Assert.False(p.IsHidden);
        // Unchanged: nothing to start.
        Assert.Null(p.SetEnabled(false, 11_000));
        Assert.Equal(TimeSpan.FromSeconds(3), p.SetEnabled(true, 20_000));
        Assert.Equal(TimeSpan.FromSeconds(1), p.Tick(22_000, held: false));
        Assert.False(p.IsHidden);
    }
}
