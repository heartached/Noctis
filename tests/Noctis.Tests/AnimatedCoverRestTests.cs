using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Noctis.Controls;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #283: an animated cover kept decoding at full frame rate while its song was paused
/// (measured 11-30 on the lyrics page: 17-18% of a core paused, the same as playing). Paused,
/// it now keeps its pace for a moment, slows down and rests on its frame, like the flowing
/// lyrics backgrounds; the shared decoder rests only when every surface showing it is paused.
/// </summary>
public class AnimatedCoverRestTests
{
    [Fact]
    public void PausedRate_HoldsThenSlowsThenRests()
    {
        Assert.Equal(1f, AnimatedCoverPolicy.PausedRate(0, 1000, 2000));
        Assert.Equal(1f, AnimatedCoverPolicy.PausedRate(999, 1000, 2000));
        Assert.Equal(0.5f, AnimatedCoverPolicy.PausedRate(2000, 1000, 2000)!.Value, 3);
        Assert.Equal(AnimatedCoverPolicy.MinPausedRate, AnimatedCoverPolicy.PausedRate(2900, 1000, 2000));
        Assert.Null(AnimatedCoverPolicy.PausedRate(3000, 1000, 2000));
        Assert.Null(AnimatedCoverPolicy.PausedRate(60000, 1000, 2000));
    }

    [Fact]
    public void Feed_RestsOnlyWhenEverySurfaceIsPaused()
    {
        Assert.False(AnimatedCoverPolicy.ShouldRest(Array.Empty<bool>()));
        Assert.True(AnimatedCoverPolicy.ShouldRest(new[] { true }));
        Assert.True(AnimatedCoverPolicy.ShouldRest(new[] { true, true }));
        Assert.False(AnimatedCoverPolicy.ShouldRest(new[] { true, false }));
    }

    [AvaloniaFact]
    public void MediaArtwork_PassesThePauseToEveryCostume()
    {
        var art = new MediaArtwork();
        var names = new[] { "CoverAnimated", "DiscAnimated", "SleeveAnimated", "CassetteAnimated" };
        Assert.All(names, n => Assert.False(art.FindControl<AnimatedCoverImage>(n)!.IsPaused));
        art.AnimatedPaused = true;
        Assert.All(names, n => Assert.True(art.FindControl<AnimatedCoverImage>(n)!.IsPaused));
        art.AnimatedPaused = false;
        Assert.All(names, n => Assert.False(art.FindControl<AnimatedCoverImage>(n)!.IsPaused));
    }
}
