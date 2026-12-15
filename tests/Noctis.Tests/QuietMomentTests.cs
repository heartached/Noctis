using System;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>12-01 perf: the Settings release (a ~150 ms block of the UI thread) runs only at a
/// moment nobody can see it. Each condition alone holds it back; with all clear it runs.</summary>
public class QuietMomentTests
{
    private static readonly QuietMoment.State Clear = new(
        WindowHidden: false, SinceInput: TimeSpan.FromSeconds(30), Playing: true,
        LyricsOnScreen: false, MiniPlayerLyricsOnScreen: false, CoverFlowOnScreen: false,
        VisualizerOnScreen: false, VideoPlaying: false);

    [Fact]
    public void AllClear_IsQuiet() => Assert.True(QuietMoment.IsQuiet(Clear));

    [Fact]
    public void EachCondition_HoldsItBack()
    {
        Assert.False(QuietMoment.IsQuiet(Clear with { SinceInput = TimeSpan.FromSeconds(9) }));
        Assert.False(QuietMoment.IsQuiet(Clear with { LyricsOnScreen = true }));
        Assert.False(QuietMoment.IsQuiet(Clear with { MiniPlayerLyricsOnScreen = true }));
        Assert.False(QuietMoment.IsQuiet(Clear with { CoverFlowOnScreen = true }));
        Assert.False(QuietMoment.IsQuiet(Clear with { VisualizerOnScreen = true }));
        Assert.False(QuietMoment.IsQuiet(Clear with { VideoPlaying = true }));
    }

    [Fact]
    public void MusicPages_HoldItBack_OnlyWhileASongPlays()
    {
        var paused = Clear with { Playing = false };
        Assert.True(QuietMoment.IsQuiet(paused with { LyricsOnScreen = true }));
        Assert.True(QuietMoment.IsQuiet(paused with { MiniPlayerLyricsOnScreen = true }));
        Assert.True(QuietMoment.IsQuiet(paused with { CoverFlowOnScreen = true }));
        Assert.True(QuietMoment.IsQuiet(paused with { VisualizerOnScreen = true }));
    }

    [Fact]
    public void HiddenWindow_IsAlwaysQuiet_UnlessTheMiniPlayerShowsPlayingLyrics()
    {
        var hidden = Clear with { WindowHidden = true, SinceInput = TimeSpan.Zero, LyricsOnScreen = true, VideoPlaying = true };
        Assert.True(QuietMoment.IsQuiet(hidden));
        Assert.False(QuietMoment.IsQuiet(hidden with { MiniPlayerLyricsOnScreen = true }));
    }
}
