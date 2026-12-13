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

    /// <summary>A 2160 px Apple cover (fragmented MP4, one fragment per keyframe) lost three
    /// pictures at every keyframe through LibVLC's own MP4 reader, so the loop stood still for a
    /// moment every 2.8 s; read by libavformat it loses none (measured 12-07). The reader stays
    /// a preference: a build without that plugin still opens the cover.</summary>
    [Fact]
    public void ACover_IsReadByLibavformat_WithLibVlcsReaderAsTheFallback()
    {
        var feedType = typeof(AnimatedCoverImage).Assembly.GetType("Noctis.Controls.AnimatedCoverFeed")!;
        var options = (string[])feedType.GetMethod("MediaOptions",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, null)!;

        Assert.Equal(new[] { ":no-audio", ":input-repeat=65535", ":avcodec-threads=4", ":demux=avformat,any" }, options);
    }

    /// <summary>Resting, LibVLC goes on redrawing its paused picture through the display
    /// callback: each of those used to be copied into a bitmap and drawn again, though it is the
    /// frame already on screen. A resting session drops them; resumed, frames go through again.</summary>
    [AvaloniaFact]
    public void ARestingDecoder_DoesNotCopyItsPausedPictureAgain()
    {
        var feedType = typeof(AnimatedCoverImage).Assembly.GetType("Noctis.Controls.AnimatedCoverFeed")!;
        var feed = Activator.CreateInstance(feedType, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null, ["cover.mp4"], null)!;
        var sessionType = feedType.GetNestedType("Session", System.Reflection.BindingFlags.NonPublic)!;
        var session = Activator.CreateInstance(sessionType, feed)!;
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var resting = sessionType.GetField("_restingApplied", flags)!;
        var pending = sessionType.GetField("_framePending", flags)!;
        var display = sessionType.GetMethod("OnDisplay", flags)!;
        // No frame is shown before the video's real size is known (12-12); this session has no player to ask.
        sessionType.GetField("_sizeKnown", flags)!.SetValue(session, true);

        resting.SetValue(session, true);
        display.Invoke(session, [IntPtr.Zero, IntPtr.Zero]);
        Assert.False((bool)pending.GetValue(session)!);

        resting.SetValue(session, false);
        display.Invoke(session, [IntPtr.Zero, IntPtr.Zero]);
        Assert.True((bool)pending.GetValue(session)!);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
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
    /// <summary>12-13: under the Settings sheet's still copy the lyrics page's cover went on decoding
    /// (~22 frames a second in the probe) and every frame asked the copy for a retake (33 in 5 s).
    /// Covered, the decoder stops on its frame at once (no hold and ease: nobody sees it), and the
    /// sheet lifting resumes it; a consumer that can still be seen keeps it going.</summary>
    [AvaloniaFact]
    public void ACoveredCover_RestsAtOnce_AndPlaysOnWhenTheSheetLifts()
    {
        var file = Path.Combine(Path.GetTempPath(), "noctis-covered-" + Guid.NewGuid().ToString("N") + ".mp4");
        File.WriteAllBytes(file, new byte[16]);
        var cover = new AnimatedCoverImage { Width = 100, Height = 100, Source = file, IsActive = true };
        var host = new Panel { Children = { cover } };
        var other = new AnimatedCoverImage { Width = 100, Height = 100, Source = file, IsActive = true, IsVisible = false };
        var window = new Window { Width = 300, Height = 300, Content = new Panel { Children = { host, other } } };
        window.Show();
        try
        {
            var feedType = typeof(AnimatedCoverImage).Assembly.GetType("Noctis.Controls.AnimatedCoverFeed")!;
            var feeds = (System.Collections.IDictionary)feedType.GetField("s_feeds",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            var feed = feeds[file]!;
            bool Resting() => (bool)feedType.GetField("_resting",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(feed)!;

            Assert.False(Resting());
            Noctis.Helpers.SheetCover.Set(host, true);
            Assert.True(cover.IsCovered);
            Assert.True(Resting());
            Noctis.Helpers.SheetCover.Set(host, false);
            Assert.False(Resting());

            // A second surface showing the same file outside the cover keeps the loop going.
            other.IsVisible = true;
            Noctis.Helpers.SheetCover.Set(host, true);
            Assert.False(Resting());
        }
        finally
        {
            Noctis.Helpers.SheetCover.Set(host, false);
            window.Close();
            try { File.Delete(file); } catch { }
        }
    }
}
