using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Xunit;
using static Noctis.Tests.ListColumnsIssue151Tests;

namespace Noctis.Tests;

/// <summary>
/// Songs list (12-18): a row's heart favourites that song, or the selection it is part of. It
/// read the view model's copy of the selection, taken when a menu last opened: select three
/// rows, open a "..." menu, close it, click another row, then the first row's heart, and all
/// three became favourites though only that one was clicked (the stars had the same bug and
/// were fixed by handing the live selection over first).
/// </summary>
public class SongsRowHeartSelection1218Tests
{
    private static Point CentreIn(Control c, Window win) =>
        c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), win)!.Value;

    private static void Click(Window win, Point p, RawInputModifiers mods = RawInputModifiers.None)
    {
        win.MouseDown(p, MouseButton.Left, mods);
        win.MouseUp(p, MouseButton.Left, mods);
        Settle(win, 2);
    }

    [AvaloniaFact]
    public void HeartAfterTheSelectionMoved_FavouritesOnlyThatSong()
    {
        var (_, view, win) = MountSongs(10);
        try
        {
            var rows = view.TrackList.GetRealizedContainers().OfType<ListBoxItem>()
                .OrderBy(r => r.TranslatePoint(default, win)!.Value.Y).ToList();
            Control TimeOf(int i) => Cell(rows[i].GetVisualDescendants().OfType<ColumnsPanel>().First(), "Time");
            Track TrackOf(int i) => (Track)rows[i].DataContext!;

            // Rows 0-2 selected, a "..." menu opened on row 0 and closed again.
            Click(win, CentreIn(TimeOf(0), win));
            Click(win, CentreIn(TimeOf(1), win), RawInputModifiers.Control);
            Click(win, CentreIn(TimeOf(2), win), RawInputModifiers.Control);
            Assert.Equal(3, view.GetSelectedTracks().Count);
            var dots = (Button)Cell(rows[0].GetVisualDescendants().OfType<ColumnsPanel>().First(), "More");
            dots.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Settle(win, 2);
            dots.ContextMenu?.Close();
            Settle(win, 2);

            // A plain click on row 5: the selection is that row alone.
            Click(win, CentreIn(TimeOf(5), win));
            Assert.Equal(new[] { TrackOf(5) }, view.GetSelectedTracks());

            // Row 0's heart: row 0 only.
            var heart = rows[0].GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("row-heart"));
            Click(win, CentreIn(heart, win));

            Assert.True(TrackOf(0).IsFavorite);
            Assert.False(TrackOf(1).IsFavorite);
            Assert.False(TrackOf(2).IsFavorite);

            // A heart on a row of the selection still does the whole selection.
            Click(win, CentreIn(TimeOf(6), win));
            Click(win, CentreIn(TimeOf(7), win), RawInputModifiers.Control);
            var heart6 = rows[6].GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("row-heart"));
            Click(win, CentreIn(heart6, win));
            Assert.True(TrackOf(6).IsFavorite);
            Assert.True(TrackOf(7).IsFavorite);
            Assert.False(TrackOf(5).IsFavorite);
        }
        finally { win.Close(); }
    }
}
