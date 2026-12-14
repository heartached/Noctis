using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Mobile.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// #mobile-beta 11-29: on Now Playing a long artist line ended "Metro Boomin, Future, Don Tol..."
/// (Duckyvictus: "scrolling animation on long titles"). The title and the artist are the mini
/// player's marquee now: a line too long for the row scrolls, one that fits sits still with no
/// loop copy and nothing ticking.
/// </summary>
public class MobileNowPlayingMarqueeTests
{
    private static (MarqueeTextBlock Title, MarqueeTextBlock Artist) Open(string title, string artist, out Avalonia.Controls.Window window, out MobileFixtures.Rig rig)
    {
        var song = MobileFixtures.Song(title, artist);
        rig = MobileFixtures.MakeRig(new[] { song }, new[] { MobileFixtures.MakeAlbum("Record", artist, song) });
        window = MobileFixtures.Mount(rig.Shell, out var view);
        rig.Shell.Player.PlayTracks(new[] { song }, 0);
        rig.Shell.OpenNowPlayingCommand.Execute(null);
        for (var i = 0; i < 4; i++) { MobileFixtures.Land(window); Dispatcher.UIThread.RunJobs(); }
        var page = view.FindControl<NowPlayingPage>("NowPlaying")!;
        return (MobileFixtures.Named<MarqueeTextBlock>(page, "TitleText"), MobileFixtures.Named<MarqueeTextBlock>(page, "ArtistText"));
    }

    [AvaloniaFact]
    public void ALongArtistAndTitle_Scroll()
    {
        var (title, artist) = Open("Around Me (with a title much too long for the Now Playing row to hold)",
            "Metro Boomin, Future, Don Toliver, 21 Savage, Travis Scott", out var window, out var rig);
        using var _ = rig;
        try
        {
            Assert.True(artist.IsScrolling, "the long artist line does not scroll");
            Assert.True(title.IsScrolling, "the long title does not scroll");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void AShortLine_SitsStill()
    {
        var (title, artist) = Open("Tone", "Band", out var window, out var rig);
        using var _ = rig;
        try
        {
            Assert.False(title.IsScrolling);
            Assert.False(artist.IsScrolling);
            Assert.Equal("Band", artist.Text);
            Assert.True(artist.IsEffectivelyVisible && title.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }
}
