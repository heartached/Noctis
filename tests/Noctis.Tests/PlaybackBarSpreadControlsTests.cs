using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #293, Settings > Player Island > Spread Controls. Off (the default), a widened island
/// keeps its three groups bunched in the middle. On, the transport sits at the pill's left end,
/// the right cluster at its right end and the track box takes the room between them. The seek
/// line and its hit strip keep their own heights (the hover bar owns them).
/// </summary>
public class PlaybackBarSpreadControlsTests
{
    private static PlayerViewModel MakePlayer() => new(
        new FakeAudioPlayer(), new FakeLibraryService(),
        new TestPersistenceService(), new FakeAnimatedCoverService());

    private static void Settle(Window win)
    {
        // The viewport widths are set after a layout pass and settle in the next one.
        for (var i = 0; i < 6; i++)
        {
            Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
        }
    }

    private static (double Left, double Right) Edges(Control c, Visual root)
    {
        var p = c.TranslatePoint(default, root) ?? default;
        return (p.X, p.X + c.Bounds.Width);
    }

    [AvaloniaFact]
    public void WideIsland_SpreadsItsGroupsToTheEnds_AndGoesBackWhenTurnedOff()
    {
        var player = MakePlayer();
        player.PlaybackBarIslandWidth = 900;
        var bar = new PlaybackBarView { DataContext = player, CompactWhenLyricsPageActive = false };
        var win = new Window { Width = 1300, Height = 200, Content = bar };
        try
        {
            win.Show();
            Settle(win);

            var island = bar.FindControl<Border>("IslandBorder")!;
            var grid = bar.FindControl<Grid>("IslandContentGrid")!;
            var title = bar.FindControl<Border>("TrackTitleViewport")!;
            var artist = bar.FindControl<Border>("ArtistNameViewport")!;
            var box = bar.FindControl<Border>("TrackInfoBox")!;
            var hit = bar.FindControl<Border>("SeekHitStrip")!;
            var left = grid.Children.OfType<StackPanel>().First(c => Grid.GetColumn(c) == 0);
            var right = grid.Children.OfType<StackPanel>().First(c => Grid.GetColumn(c) == 2);
            Assert.Equal(900, island.Width);

            // Off: the stock layout, bunched in the middle of the wide pill.
            Assert.False(player.IslandSpreadControls);
            Assert.Equal(160, title.Bounds.Width, 1);
            var stockBox = box.Bounds.Width;
            var stockHit = hit.Bounds.Height;
            var (isleL, isleR) = Edges(island, win);
            Assert.True(Edges(left, win).Left - isleL > 100, "the stock layout should leave the pill's left end empty");

            // On: the clusters go to the two ends, the track box takes what is between.
            player.IslandSpreadControls = true;
            Settle(win);
            var gap = Edges(left, win).Left - isleL;
            Assert.InRange(gap, 0, 30);
            Assert.InRange(isleR - Edges(right, win).Right, 0, 30);
            Assert.True(title.Bounds.Width > 400, $"title viewport {title.Bounds.Width}");
            Assert.Equal(title.Bounds.Width, artist.Bounds.Width, 1);
            Assert.True(box.Bounds.Width > stockBox + 240, $"track box {box.Bounds.Width} vs stock {stockBox}");
            // Nothing runs past the pill, and the box ends where the right cluster starts.
            Assert.True(Edges(box, win).Right <= Edges(right, win).Left + 0.5);
            Assert.Equal(stockHit, hit.Bounds.Height);

            // A narrower island: the box follows it down.
            var wide = title.Bounds.Width;
            player.PlaybackBarIslandWidth = 760;
            Settle(win);
            Assert.Equal(wide - 140, title.Bounds.Width, 2);
            Assert.Equal(title.Bounds.Width, artist.Bounds.Width, 1);
            Assert.InRange(Edges(left, win).Left - Edges(island, win).Left, 0, 30);
            Assert.InRange(Edges(island, win).Right - Edges(right, win).Right, 0, 30);
            Assert.True(Edges(box, win).Right <= Edges(right, win).Left + 0.5, "the track box runs under the right cluster");

            // The mid shape (titles 110 wide by style): the box still takes the pill's spare
            // room, so it sits between 110 and 160 with the groups at the two ends.
            player.PlaybackBarIslandWidth = 560;
            Settle(win);
            Assert.InRange(title.Bounds.Width, 110, 160);
            Assert.InRange(Edges(left, win).Left - Edges(island, win).Left, 0, 30);
            Assert.InRange(Edges(island, win).Right - Edges(right, win).Right, 0, 30);
            player.PlaybackBarIslandWidth = 760;
            Settle(win);
            Assert.Equal(wide - 140, title.Bounds.Width, 2);

            // Off again: exactly the stock layout.
            player.IslandSpreadControls = false;
            Settle(win);
            Assert.Equal(160, title.Bounds.Width, 1);
            Assert.Equal(160, artist.Bounds.Width, 1);
            Assert.True(Edges(left, win).Left - Edges(island, win).Left > 60, "off: the groups are back in the middle");
            Assert.Equal(stockBox, box.Bounds.Width, 1);
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>At the stock width there is no room to hand out, so the option changes nothing;
    /// and the lyrics page's own pill never spreads.</summary>
    [AvaloniaFact]
    public void StockWidth_AndTheLyricsPagePill_LookTheSameWithTheOptionOn()
    {
        // The ring's width is an app resource (IslandOutlineThickness, Settings › Appearance ›
        // Borders): without the app's styles the ring had no width and the track box more room.
        AddToPlaylistDialogTests.EnsureAppStyles();
        var player = MakePlayer();
        player.IslandSpreadControls = true;
        var bar = new PlaybackBarView { DataContext = player, CompactWhenLyricsPageActive = false };
        var win = new Window { Width = 1300, Height = 200, Content = bar };
        try
        {
            win.Show();
            Settle(win);
            var title = bar.FindControl<Border>("TrackTitleViewport")!;
            Assert.Equal(160, title.Bounds.Width, 1);
        }
        finally { win.Close(); }

        var lyricsPlayer = MakePlayer();
        lyricsPlayer.IslandSpreadControls = true;
        lyricsPlayer.PlaybackBarIslandWidth = 900;
        lyricsPlayer.IsLyricsPageActive = true;
        var pill = new PlaybackBarView { DataContext = lyricsPlayer }; // the lyrics page's own compact bar
        var win2 = new Window { Width = 1300, Height = 200, Content = pill };
        try
        {
            win2.Show();
            Settle(win2);
            Assert.Equal(160, pill.FindControl<Border>("TrackTitleViewport")!.Width);
        }
        finally { win2.Close(); }
    }
}
