using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.ViewModels;
using Xunit;
using static Noctis.Tests.ListColumnsIssue151Tests;

namespace Noctis.Tests;

/// <summary>
/// Songs list (12-18): a double-click on a row's rating stars rates; it must not start a song.
/// The stars take their press (RatingStars marks it handled), so the list's own selection never
/// moves to that row, and the double-click played whichever row was clicked before.
/// </summary>
public class SongsRowDoubleClick1218Tests
{
    private static PlayerViewModel Player(LibrarySongsViewModel vm) =>
        (PlayerViewModel)typeof(LibrarySongsViewModel)
            .GetField("_player", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(vm)!;

    private static Point CentreIn(Control c, Window win) =>
        c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), win)!.Value;

    [AvaloniaFact]
    public void DoubleClickOnTheStars_DoesNotPlayAnySong()
    {
        var (vm, view, win) = MountSongs(10);
        try
        {
            var rows = view.TrackList.GetRealizedContainers().OfType<ListBoxItem>()
                .OrderBy(r => r.TranslatePoint(default, win)!.Value.Y).ToList();
            // A plain click on the first row's time: the list's selection is that row.
            var time = Cell(rows[0].GetVisualDescendants().OfType<ColumnsPanel>().First(), "Time");
            var p = CentreIn(time, win);
            win.MouseDown(p, MouseButton.Left);
            win.MouseUp(p, MouseButton.Left);
            Settle(win, 2);
            Assert.Same(rows[0].DataContext, view.TrackList.SelectedItem);
            var player = Player(vm);
            Assert.Null(player.CurrentTrack);

            // Double-click the third row's stars.
            var stars = rows[2].GetVisualDescendants().OfType<RatingStars>().Single();
            var s = CentreIn(stars, win);
            for (var i = 0; i < 2; i++)
            {
                win.MouseDown(s, MouseButton.Left);
                win.MouseUp(s, MouseButton.Left);
            }
            Settle(win, 2);

            Assert.Null(player.CurrentTrack);

            // A double-click on the row itself still plays that row.
            var other = CentreIn(Cell(rows[1].GetVisualDescendants().OfType<ColumnsPanel>().First(), "Time"), win);
            for (var i = 0; i < 2; i++)
            {
                win.MouseDown(other, MouseButton.Left);
                win.MouseUp(other, MouseButton.Left);
            }
            Settle(win, 2);
            Assert.Same(rows[1].DataContext, player.CurrentTrack);
        }
        finally { win.Close(); }
    }
}
