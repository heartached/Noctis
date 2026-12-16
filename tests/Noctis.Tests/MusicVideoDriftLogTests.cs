using Noctis.Controls;
using Xunit;

namespace Noctis.Tests;

/// <summary>12-16: a music video's distance from the song, summed up in the log every 30 s of play
/// (positive = the picture is behind the song).</summary>
public class MusicVideoDriftLogTests
{
    [Fact]
    public void AWindowOfPlay_IsSummedUp_ThenStartsOver()
    {
        var log = new MusicVideoDriftLog();
        string? line = null;
        var now = 1000L;
        for (var i = 0; i < 200 && line == null; i++, now += 250)
            line = log.Add(i % 10 == 0 ? 400 : 40, corrected: i == 50, rate: 1.0, now);
        Assert.NotNull(line);
        Assert.StartsWith("median +40 ms, 95% 400 ms, max 400 ms, 1 seeks, rate 1.000, 121 checks in 30 s", line);
        Assert.Null(log.Add(10, false, 1.0, now + 250)); // a new window
    }

    [Fact]
    public void APause_StartsANewWindow_AndTheNumbersAreInvariant()
    {
        var log = new MusicVideoDriftLog();
        log.Add(-900, false, 1.12, 0);
        log.Reset();
        Assert.Null(log.Add(-30, false, 1.12, 29_000));
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var line = log.Add(-30, false, 1.12, 59_400);
            Assert.Equal("median -30 ms, 95% 30 ms, max 30 ms, 0 seeks, rate 1.120, 2 checks in 30 s", line);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
    }
}
