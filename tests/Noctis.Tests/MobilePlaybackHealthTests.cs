using Noctis.Mobile.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The phone's audio stutter diagnostics (#mobile-beta 12-01): the lines that tell a collection
/// holding the playback thread from the device's own output path, read off the position tick.
/// </summary>
public class MobilePlaybackHealthTests
{
    private readonly int[] _gcs = new int[3];
    private PlaybackHealth Health() => new(g => _gcs[g]);

    [Fact]
    public void OnTimeTicks_WriteNothing()
    {
        var health = Health();
        for (var t = 0; t <= 5000; t += 250) Assert.Null(health.Tick(t, 250));
    }

    [Fact]
    public void ALateTick_IsWrittenWithTheCollectionsAroundIt_AtMostOnceATenSeconds()
    {
        var health = Health();
        health.Tick(0, 250);
        health.Tick(250, 250);
        _gcs[0] = 1;
        var line = health.Tick(250 + 250 + 420, 250, () => true);
        Assert.Equal("Main thread held 420 ms while playing (last 2 s: GC0/1/2 +1/+0/+0, main thread up to 420 ms late, app in background)", line);

        Assert.Null(health.Tick(920 + 250 + 300, 250));   // within ten seconds: counted, not written
        var next = health.Tick(20_000, 250);
        Assert.NotNull(next);
        Assert.EndsWith("; 1 more since the last such line", next);
    }

    [Fact]
    public void TheGapBeforeARestartedChain_IsNoLateness()
    {
        var health = Health();
        health.Tick(0, 250);
        health.Restart();   // paused, then resumed a minute later
        Assert.Null(health.Tick(60_000, 250));
    }

    [Fact]
    public void AnUnderrun_SaysWhetherTheFeedWasLate()
    {
        var health = Health();
        health.Tick(0, 250);
        _gcs[0] = 2;
        _gcs[2] = 1;
        health.Tick(900, 250);
        var held = health.Underrun(1000, 500, 640, "process foreground service (125)");
        Assert.Equal("Audio underrun 1: the output ran dry (buffer 500 ms, nothing written for 640 ms: the playback thread fed it too late); " +
                     "last 2 s: GC0/1/2 +2/+0/+1, main thread up to 650 ms late; process foreground service (125)", held);
        var device = health.Underrun(1100, 500, 20, "process foreground (100)");
        Assert.StartsWith("Audio underrun 2: the output ran dry (buffer 500 ms, nothing written for 20 ms: fed on time: the device's output path)", device);
        Assert.Equal(2, health.Underruns);
    }
}
