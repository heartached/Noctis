using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-18, the playlist page: no "PLAYLIST" caption over the name, "Add a description"
/// without the dots, and a song held and moved in the list lifts and moves as the queue's
/// does: the row itself lifted (its columns, its size), no table-wide swing with the
/// pointer's speed, the rows between sliding exactly one row to make room, and the move saved.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class PlaylistPage1218Tests
{
    public PlaylistPage1218Tests() => ArtistCredit.ResetToDefaults();

    private sealed class CountingPersistence : TestPersistenceService
    {
        public int PlaylistSaves;
        public override Task SavePlaylistsAsync(List<Playlist> playlists)
        {
            PlaylistSaves++;
            return Task.CompletedTask;
        }
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    /// <summary>One frame: jobs, a render tick, and real time for the drag's frame clock.</summary>
    private static void Frame(int n = 1)
    {
        for (var i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(16);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private sealed record Page(Window Win, PlaylistView View, ListBox List, PlaylistViewModel Vm, Playlist Playlist, CountingPersistence Persistence);

    private static async Task<Page> Mount(int count = 12)
    {
        EnsureAppStyles();
        var tracks = Enumerable.Range(0, count).Select(i => new Track
        {
            Id = Guid.NewGuid(), Title = "t" + i, Artist = "A", AlbumArtist = "A", Album = "Album " + i,
            AlbumId = Guid.NewGuid(), Duration = TimeSpan.FromSeconds(200 + i), FilePath = "C:/m/" + i + ".mp3",
        }).ToList();
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(tracks);
        var persistence = new CountingPersistence();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var pl = new Playlist { Id = Guid.NewGuid(), Name = "P", TrackIds = tracks.Select(t => t.Id).ToList() };
        sidebar.Playlists.Add(pl);
        var vm = new PlaylistViewModel(pl, player, lib, persistence, sidebar);
        var view = new PlaylistView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        var list = view.FindControl<ListBox>("TrackList")!;
        // A long list realizes only the rows on show (the first dozen fit).
        for (var i = 0; i < 300 && list.GetRealizedContainers().Count() < Math.Min(count, 12); i++)
        {
            Frame();
            await Task.Delay(1);
        }
        Frame(2);
        return new Page(win, view, list, vm, pl, persistence);
    }

    private static ListBoxItem Row(ListBox list, int index) => (ListBoxItem)list.ContainerFromIndex(index)!;

    /// <summary>A point on the row's # cell (not on a link or button).</summary>
    private static Point Grip(Window win, ListBoxItem row) => row.TranslatePoint(new Point(17, row.Bounds.Height - 20), win)!.Value;

    private static Border Body(ListBoxItem row) => row.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("row-body"));

    private static double Offset(Control row) => row.RenderTransform is TranslateTransform t ? t.Y : 0;

    private static string Order(PlaylistViewModel vm) => string.Join(",", vm.Tracks.Select(t => t.Title));

    private static IEnumerable<string?> Texts(Visual root) => root.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text);

    [AvaloniaFact]
    public async Task Header_HasNoPlaylistCaption_OpenOrFolded()
    {
        var page = await Mount();
        try
        {
            var header = page.View.FindControl<Grid>("Header")!;
            var text = page.View.FindControl<StackPanel>("HeaderText")!;
            Assert.DoesNotContain("PLAYLIST", Texts(header));
            // The name is the header text's first line now; the facts follow it.
            Assert.Contains(page.View.FindControl<Button>("NameButton")!, text.Children[0].GetVisualDescendants());
            Assert.Equal("P", page.View.FindControl<TextBlock>("HeaderName")!.Text);

            // Folded (the row pinned at the top): still no caption anywhere on the page.
            var scroller = page.View.FindControl<ScrollViewer>("PageScrollViewer")!;
            scroller.Offset = new Vector(0, page.View.FoldTravel + 5);
            Frame(2);
            page.View.UpdateFold();
            Assert.True(page.View.IsFolded);
            Assert.DoesNotContain("PLAYLIST", Texts(page.View));
        }
        finally { page.Win.Close(); }
    }

    [AvaloniaFact]
    public async Task AddDescription_HasNoDots()
    {
        var page = await Mount(3);
        try
        {
            Assert.Contains("Add a description", Texts(page.View.FindControl<Grid>("Header")!));
            Assert.DoesNotContain(Texts(page.View), t => t != null && t.StartsWith("Add a description", StringComparison.Ordinal) && t.Length > "Add a description".Length);
        }
        finally { page.Win.Close(); }
    }

    [Fact]
    public void LiftScale_OnAWideCard_WidensByTheQueueCardsDips()
    {
        // Up to the queue drawer's width: the scale as designed.
        Assert.Equal(1.035, LiquidReorder.WidthScale(1.035, 300), 6);
        Assert.Equal(1.035, LiquidReorder.WidthScale(1.035, LiquidReorder.FullScaleWidth), 6);
        // A table-wide card grows by the same DIPs as a card FullScaleWidth wide, not 3.5% of 1400.
        var w = 1400.0;
        Assert.Equal(LiquidReorder.FullScaleWidth * 0.035, w * (LiquidReorder.WidthScale(1.035, w) - 1), 6);
        Assert.Equal(1, LiquidReorder.WidthScale(1, w));
    }

    /// <summary>Hold row 3, move it up over row 1, hold still, drop: the card is the row (its
    /// columns, its width and height) and stays under the pointer; rows 1 and 2 slide down exactly
    /// one row and the others stay; the card's width barely changes; the drop saves the order.</summary>
    [AvaloniaFact]
    public async Task HoldAndMove_LiftsTheRow_RowsMakeRoom_AndTheMoveIsSaved()
    {
        var page = await Mount();
        var (win, list, vm) = (page.Win, page.List, page.Vm);
        try
        {
            var card = page.View.FindControl<Border>("PlaylistDragPreview")!;
            var wrapper = page.View.FindControl<Grid>("TrackListWrapper")!;
            var dragged = vm.Tracks[3];
            var start = Grip(win, Row(list, 3));
            var end = Grip(win, Row(list, 1));
            var rowPitch = Row(list, 1).Bounds.Height;
            var bodyHeight = Body(Row(list, 3)).Bounds.Height;
            // Where row 1's body sits (the card lands there and the pointer holds it there).
            var row1Body = Body(Row(list, 1)).TranslatePoint(default, wrapper)!.Value.Y;

            win.MouseMove(start, RawInputModifiers.None);
            win.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            Frame();
            Assert.False(card.IsVisible);
            var widths = new List<double>();
            var scale = () => ((TransformGroup)card.RenderTransform!).Children.OfType<ScaleTransform>().First();
            for (var i = 1; i <= 12; i++)
            {
                win.MouseMove(start + (end - start) * (i / 12.0), RawInputModifiers.LeftMouseButton);
                Frame();
                if (card.IsVisible) widths.Add(card.Bounds.Width * scale().ScaleX);
            }
            Frame(25); // held still

            // The card: the row itself, lifted.
            Assert.True(card.IsVisible);
            Assert.Same(dragged, card.DataContext);
            Assert.Equal(list.Bounds.Width, card.Bounds.Width, 0);
            Assert.Equal(bodyHeight, card.Bounds.Height, 1);
            Assert.Contains("Album 3", Texts(card));          // the row's album column
            Assert.Contains(dragged.DurationFormatted, Texts(card));
            Assert.Contains(dragged.TitleDisplay, Texts(card));
            // It sits where the pointer holds it: over row 1's place.
            var cardY = ((TransformGroup)card.RenderTransform!).Children.OfType<TranslateTransform>().First().Y;
            Assert.InRange(cardY, row1Body - 1.5, row1Body + 1.5);
            // No table-wide swing: the lifted card is at most the queue card's lift wider, all the way.
            widths.Add(card.Bounds.Width * scale().ScaleX);
            Assert.All(widths, w => Assert.InRange(w - card.Bounds.Width, 0, LiquidReorder.FullScaleWidth * 0.036 + 0.5));

            // The rows: the lifted one's place is empty, rows 1-2 slid down exactly one row.
            Assert.Equal(0, Row(list, 3).Opacity);
            Assert.Equal(0, Offset(Row(list, 0)));
            Assert.Equal(rowPitch, Offset(Row(list, 1)), 1);
            Assert.Equal(rowPitch, Offset(Row(list, 2)), 1);
            Assert.Equal(0, Offset(Row(list, 4)));

            win.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
            for (var i = 0; i < 60 && Order(vm) == "t0,t1,t2,t3,t4,t5,t6,t7,t8,t9,t10,t11"; i++) Frame();
            // A yielding pump: the card's hide is a DispatcherTimer, and headless ones fire only across awaits.
            for (var i = 0; i < 40 && card.IsVisible; i++)
            {
                await Task.Delay(16);
                Frame();
            }

            Assert.Equal("t0,t3,t1,t2,t4,t5,t6,t7,t8,t9,t10,t11", Order(vm));
            Assert.Equal(vm.Tracks.Select(t => t.Id), page.Playlist.TrackIds);
            Assert.True(page.Persistence.PlaylistSaves > 0);
            Assert.False(card.IsVisible);
            Assert.All(list.GetRealizedContainers(), c =>
            {
                Assert.Equal(1, c.Opacity);
                Assert.Equal(0, Offset(c));
            });
        }
        finally { win.Close(); }
    }

    /// <summary>Lets the drop's glide land and the card's hide timer fire (headless timers fire
    /// only across awaits).</summary>
    private static async Task Land(Border card, Func<bool> moved)
    {
        for (var i = 0; i < 60 && !moved(); i++) Frame();
        for (var i = 0; i < 40 && card.IsVisible; i++)
        {
            await Task.Delay(16);
            Frame();
        }
    }

    /// <summary>Rows 1, 3 and 5 selected, row 3 held and moved down over row 8: all three are
    /// lifted out at once (as the queue's selection is), the others close up around one gap three
    /// rows tall, and the drop lands them together, in order, with the held row under the card.</summary>
    [AvaloniaFact]
    public async Task ASelectionDrag_LiftsEverySelectedRow_AndLandsThemTogetherInOrder()
    {
        var page = await Mount();
        var (win, list, vm) = (page.Win, page.List, page.Vm);
        try
        {
            var card = page.View.FindControl<Border>("PlaylistDragPreview")!;
            // The header folded, so rows 0-11 are all on screen.
            page.View.FindControl<ScrollViewer>("PageScrollViewer")!.Offset = new Vector(0, page.View.FoldTravel);
            Frame(3);
            void Click(int row, RawInputModifiers mods)
            {
                var p = Grip(win, Row(list, row));
                win.MouseMove(p, mods);
                win.MouseDown(p, MouseButton.Left, mods);
                Frame();
                win.MouseUp(p, MouseButton.Left, mods);
                Frame();
            }
            Click(1, RawInputModifiers.None);
            Click(3, RawInputModifiers.Control);
            Click(5, RawInputModifiers.Control);
            var pitch = Row(list, 2).Bounds.Height;

            var start = Grip(win, Row(list, 3));
            var end = Grip(win, Row(list, 8));
            win.MouseMove(start, RawInputModifiers.None);
            win.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            Frame();
            for (var i = 1; i <= 12; i++)
            {
                win.MouseMove(start + (end - start) * (i / 12.0), RawInputModifiers.LeftMouseButton);
                Frame();
            }
            Frame(25); // held still

            Assert.True(card.IsVisible);
            Assert.True(page.View.FindControl<Border>("PlaylistDragCount")!.IsVisible);
            // Every selected row is lifted, not only the held one.
            Assert.Equal(0, Row(list, 1).Opacity);
            Assert.Equal(0, Row(list, 3).Opacity);
            Assert.Equal(0, Row(list, 5).Opacity);
            Assert.Equal(1, Row(list, 2).Opacity);
            // The block lands at 7 (in the list without it), so the held row sits at 8 under the card:
            // rows 2, 4 close up over the holes, 6-9 move up by the three rows, 10 and on stay.
            Assert.Equal(0, Offset(Row(list, 0)));
            Assert.Equal(-pitch, Offset(Row(list, 2)), 1);
            Assert.Equal(-2 * pitch, Offset(Row(list, 4)), 1);
            Assert.Equal(-3 * pitch, Offset(Row(list, 6)), 1);
            Assert.Equal(-3 * pitch, Offset(Row(list, 9)), 1);
            Assert.Equal(0, Offset(Row(list, 10)));

            win.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
            await Land(card, () => Order(vm) != "t0,t1,t2,t3,t4,t5,t6,t7,t8,t9,t10,t11");

            Assert.Equal("t0,t2,t4,t6,t7,t8,t9,t1,t3,t5,t10,t11", Order(vm));
            Assert.Equal(vm.Tracks.Select(t => t.Id), page.Playlist.TrackIds);
            Assert.True(page.Persistence.PlaylistSaves > 0);
            Assert.False(card.IsVisible);
            Assert.All(list.GetRealizedContainers(), c =>
            {
                Assert.Equal(1, c.Opacity);
                Assert.Equal(0, Offset(c));
            });
        }
        finally { win.Close(); }
    }

    private static void ClickRow(Page page, int row, RawInputModifiers mods)
    {
        var p = Grip(page.Win, Row(page.List, row));
        page.Win.MouseMove(p, mods);
        page.Win.MouseDown(p, MouseButton.Left, mods);
        Frame();
        page.Win.MouseUp(p, MouseButton.Left, mods);
        Frame();
    }

    /// <summary>Selects <paramref name="rows"/>, holds row <paramref name="held"/> and moves it over
    /// row <paramref name="over"/>'s place, then holds still. Returns where the pointer is.</summary>
    private static Point DragSelection(Page page, int[] rows, int held, int over)
    {
        // The header folded, so rows 0-11 are all on screen.
        page.View.FindControl<ScrollViewer>("PageScrollViewer")!.Offset = new Vector(0, page.View.FoldTravel);
        Frame(3);
        ClickRow(page, rows[0], RawInputModifiers.None);
        foreach (var r in rows.Skip(1)) ClickRow(page, r, TestKeys.Primary);
        Assert.Equal(rows.Length, page.Vm.CtrlSelectedTracks.Count);
        var start = Grip(page.Win, Row(page.List, held));
        var end = Grip(page.Win, Row(page.List, over));
        page.Win.MouseMove(start, RawInputModifiers.None);
        page.Win.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        Frame();
        for (var i = 1; i <= 12; i++)
        {
            page.Win.MouseMove(start + (end - start) * (i / 12.0), RawInputModifiers.LeftMouseButton);
            Frame();
        }
        Frame(30); // held still: the card has caught up, the rows have slid
        return end;
    }

    /// <summary>GitHub #325, on the playlist page: the drag card shows every carried song, each over
    /// its own slot of the gap the block opened (it showed the held one, the rest was empty space);
    /// the drop lands them where they showed.</summary>
    [AvaloniaTheory]
    [InlineData(new[] { 1, 3, 5 }, 3, 8, 7)]   // spread out, the middle one held, moved down
    [InlineData(new[] { 6, 7, 8 }, 6, 1, 1)]   // a block, its first held, moved up
    [InlineData(new[] { 0, 1, 2, 3 }, 3, 9, 6)] // four (as in the issue), the last held, moved down
    public async Task ASelectionDrag_TheCardShowsEverySong_OverItsOwnSlot(int[] rows, int held, int over, int landAt)
    {
        var page = await Mount();
        try
        {
            var card = page.View.FindControl<Border>("PlaylistDragPreview")!;
            var wrapper = page.View.FindControl<Grid>("TrackListWrapper")!;
            var before = page.Vm.Tracks.ToList();
            // Where a row's title sits below its body's top, the same in every row.
            var sample = Row(page.List, 0);
            var title0 = sample.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("one-line-explicit-title"));
            var titleInBody = title0.TranslatePoint(new Point(0, title0.Bounds.Height / 2), Body(sample))!.Value.Y;
            var bodyHeight = Body(sample).Bounds.Height;

            var at = DragSelection(page, rows, held, over);
            Assert.True(card.IsVisible);
            double BodyTop(int slot)
            {
                var row = Row(page.List, slot);
                return LiquidReorder.SlotTop(page.List, slot, wrapper)!.Value + Body(row).TranslatePoint(default, row)!.Value.Y;
            }
            for (var k = 0; k < rows.Length; k++)
            {
                var song = before[rows[k]];
                var title = card.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.Text == song.TitleDisplay && t.IsEffectivelyVisible && t.Bounds.Width > 1);
                Assert.True(title != null, $"the card does not show selected song {k + 1} of {rows.Length} ({song.Title}); it shows: "
                    + string.Join(" | ", Texts(card).Where(t => t is { Length: > 1 } && t[0] == 't')));
                var y = title!.TranslatePoint(new Point(0, title.Bounds.Height / 2), wrapper)!.Value.Y;
                Assert.InRange(y - (BodyTop(landAt + k) + titleInBody), -2.5, 2.5);
                Assert.Contains(song.Album, Texts(card));
                Assert.Contains(song.DurationFormatted, Texts(card));
            }
            // The card spans the gap: the first slot's body top to the last one's bottom.
            Assert.InRange(card.TranslatePoint(default, wrapper)!.Value.Y - BodyTop(landAt), -4, 4);
            Assert.InRange(card.TranslatePoint(new Point(0, card.Bounds.Height), wrapper)!.Value.Y
                - (BodyTop(landAt + rows.Length - 1) + bodyHeight), -4, 4);

            page.Win.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
            await Land(card, () => !page.Vm.Tracks.SequenceEqual(before));
            var expected = before.Where((_, i) => !rows.Contains(i)).ToList();
            expected.InsertRange(landAt, rows.Select(i => before[i]));
            Assert.Equal(string.Join(",", expected.Select(t => t.Title)), Order(page.Vm));
            Assert.False(card.IsVisible);

            // The next drag of one row carries that row alone, on a card one row tall.
            page.Win.MouseMove(new Point(5, 5), RawInputModifiers.None);
            ClickRow(page, 10, RawInputModifiers.None);
            var start = Grip(page.Win, Row(page.List, 10));
            page.Win.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            page.Win.MouseMove(start + new Point(0, -12), RawInputModifiers.LeftMouseButton);
            Frame(5);
            Assert.True(card.IsVisible);
            Assert.Equal(bodyHeight, card.Bounds.Height, 1);
            Assert.Single(card.GetVisualDescendants().OfType<TextBlock>(), t => before.Any(b => b.TitleDisplay == t.Text));
            page.Win.MouseUp(start, MouseButton.Left, RawInputModifiers.None);
            Frame(20);
        }
        finally { page.Win.Close(); }
    }

    /// <summary>Esc during a selection drag cancels it, as in the queue (GitHub #325): the rows come
    /// back, nothing moves on the release, the selection stays. It cleared the selection and the
    /// drop still moved the block.</summary>
    [AvaloniaFact]
    public async Task Escape_CancelsASelectionDrag_NothingMoves_TheSelectionStays()
    {
        var page = await Mount();
        try
        {
            var card = page.View.FindControl<Border>("PlaylistDragPreview")!;
            var order = Order(page.Vm);
            var at = DragSelection(page, new[] { 1, 3, 5 }, 3, 8);
            Assert.True(card.IsVisible);
            page.Win.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
            Frame(5);
            Assert.False(card.IsVisible);
            page.Win.MouseMove(at + new Point(0, -40), RawInputModifiers.LeftMouseButton);
            Frame(3);
            Assert.False(card.IsVisible);
            page.Win.MouseUp(at + new Point(0, -40), MouseButton.Left, RawInputModifiers.None);
            await Land(card, () => Order(page.Vm) != order);
            Assert.Equal(order, Order(page.Vm));
            Assert.Equal(0, page.Persistence.PlaylistSaves);
            Assert.Equal(new[] { "t1", "t3", "t5" }, page.Vm.CtrlSelectedTracks.Select(t => t.Title).Order());
            Assert.All(page.List.GetRealizedContainers(), c =>
            {
                Assert.Equal(1, c.Opacity);
                Assert.Equal(0, Offset(c));
            });
        }
        finally { page.Win.Close(); }
    }

    /// <summary>Fifty songs, row 2 held and moved down to the bottom of the rows on show (over the
    /// playback island's room) and held still: the page scrolls, as the queue's list does; the card
    /// stays under the pointer, only the held song's row is empty however the rows are recycled,
    /// and nothing scrolls once the pointer is back in the middle. Dropped over a row that came
    /// into view only by the scroll, the song lands there and the order is saved.</summary>
    [AvaloniaFact]
    public async Task ADragHeldAtTheBottomEdge_ScrollsTheList_AndDropsOnTheSongUnderThePointer()
    {
        var page = await Mount(50);
        var (win, list, vm) = (page.Win, page.List, page.Vm);
        try
        {
            var card = page.View.FindControl<Border>("PlaylistDragPreview")!;
            var wrapper = page.View.FindControl<Grid>("TrackListWrapper")!;
            var scroller = page.View.FindControl<ScrollViewer>("PageScrollViewer")!;
            var before = vm.Tracks.ToList();
            var rowHeight = Row(list, 2).Bounds.Height;
            var grab = rowHeight - 20 - Body(Row(list, 2)).TranslatePoint(default, Row(list, 2))!.Value.Y;
            var start = Grip(win, Row(list, 2));
            var edgeY = scroller.TranslatePoint(new Point(0, scroller.Viewport.Height - TrackListKeys<PlaylistRow>.BottomInset - 10), win)!.Value.Y;
            var edge = new Point(start.X, edgeY);
            double CardTopOnScreen() => wrapper.TranslatePoint(
                new Point(0, ((TransformGroup)card.RenderTransform!).Children.OfType<TranslateTransform>().First().Y), win)!.Value.Y;

            win.MouseMove(start, RawInputModifiers.None);
            win.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            Frame();
            for (var i = 1; i <= 12; i++)
            {
                win.MouseMove(start + (edge - start) * (i / 12.0), RawInputModifiers.LeftMouseButton);
                Frame();
            }
            var offset0 = scroller.Offset.Y;
            var otherHidden = 0;
            // Held still: the page scrolls on its own, recycling rows (a row scrolled off the top is
            // handed the next song in at the bottom).
            var recycled = 0;
            var indexOf = new Dictionary<Control, int>();
            for (var i = 0; i < 120 && scroller.Offset.Y < offset0 + 700; i++)
            {
                Frame();
                foreach (var c in list.GetRealizedContainers())
                {
                    var index = list.IndexFromContainer(c);
                    if (indexOf.TryGetValue(c, out var was) && was != index) recycled++;
                    indexOf[c] = index;
                    if (c.IsVisible && c.Opacity == 0 && index != 2) otherHidden++;
                }
            }
            Frame(10);

            Assert.True(card.IsVisible);
            Assert.True(scroller.Offset.Y > offset0 + 500, $"scrolled {scroller.Offset.Y - offset0}");
            Assert.True(recycled > 0);
            Assert.Equal(0, otherHidden);
            // The card is still under the pointer (it moved with the page).
            Assert.InRange(CardTopOnScreen(), edgeY - grab - 4, edgeY - grab + 4);

            // Back over the middle of the rows on show: the scroll stops, the drop goes to the row there.
            var middle = scroller.TranslatePoint(new Point(0, scroller.Viewport.Height / 2), win)!.Value.Y;
            var k = Enumerable.Range(0, vm.PageTracks.Count)
                .Where(i => LiquidReorder.SlotTop(list, i, win) is not null)
                .OrderBy(i => Math.Abs(LiquidReorder.SlotTop(list, i, win)!.Value + rowHeight / 2 - middle))
                .First();
            Assert.True(k > 12, $"row {k} under the middle");
            var over = new Point(start.X, LiquidReorder.SlotTop(list, k, win)!.Value + rowHeight - 20);
            for (var i = 1; i <= 6; i++)
            {
                win.MouseMove(edge + (over - edge) * (i / 6.0), RawInputModifiers.LeftMouseButton);
                Frame();
            }
            var held = scroller.Offset.Y;
            Frame(25);
            Assert.Equal(held, scroller.Offset.Y);
            Assert.Equal(1, Row(list, k).Opacity);

            win.MouseUp(over, MouseButton.Left, RawInputModifiers.None);
            await Land(card, () => !ReferenceEquals(vm.Tracks[2], before[2]));

            var expected = before.ToList();
            expected.RemoveAt(2);
            expected.Insert(k, before[2]);
            Assert.Equal(string.Join(",", expected.Select(t => t.Title)), Order(vm));
            Assert.Equal(vm.Tracks.Select(t => t.Id), page.Playlist.TrackIds);
            Assert.True(page.Persistence.PlaylistSaves > 0);
            Assert.False(card.IsVisible);
            Assert.All(list.GetRealizedContainers(), c =>
            {
                Assert.Equal(1, c.Opacity);
                Assert.Equal(0, Offset(c));
            });
        }
        finally { win.Close(); }
    }

    /// <summary>The page's drag motion (private to the view): where the rows are headed.</summary>
    private static LiquidReorder? Motion(PlaylistView view) =>
        (LiquidReorder?)typeof(PlaylistView).GetField("_liquid", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(view);

    /// <summary>Fifty songs, the header folded and the page scrolled down, row held and moved up to
    /// just under the pinned row and the column names, held still: the page scrolls up and stops
    /// with the first song right under the column names (the header stays folded), the card stays
    /// under the pointer, and the drop lands on the song under the pointer (the first) and is saved.</summary>
    [AvaloniaFact]
    public async Task ADragHeldAtTheTopEdge_ScrollsUpToTheFirstSong_NotIntoTheHeader_AndDropsThere()
    {
        var page = await Mount(50);
        var (win, list, vm) = (page.Win, page.List, page.Vm);
        try
        {
            var card = page.View.FindControl<Border>("PlaylistDragPreview")!;
            var wrapper = page.View.FindControl<Grid>("TrackListWrapper")!;
            var scroller = page.View.FindControl<ScrollViewer>("PageScrollViewer")!;
            var content = (Visual)scroller.Content!;
            var rowHeight = Row(list, 2).Bounds.Height;
            // Folded, with the first song about twenty rows above the column names.
            var listTop = wrapper.TranslatePoint(default, content)!.Value.Y;
            scroller.Offset = new Vector(0, listTop - page.View.PinnedHeight + 20 * rowHeight);
            for (var i = 0; i < 10; i++) Frame();
            Assert.True(page.View.IsFolded);
            var before = vm.Tracks.ToList();

            // The row on show nearest the middle of the page.
            var middle = scroller.TranslatePoint(new Point(0, scroller.Viewport.Height / 2), win)!.Value.Y;
            var source = Enumerable.Range(0, vm.PageTracks.Count)
                .Where(i => list.ContainerFromIndex(i) is { IsVisible: true })
                .OrderBy(i => Math.Abs(LiquidReorder.SlotTop(list, i, win)!.Value + rowHeight / 2 - middle))
                .First();
            Assert.InRange(source, 21, 40);
            var grab = rowHeight - 20 - Body(Row(list, source)).TranslatePoint(default, Row(list, source))!.Value.Y;
            var start = Grip(win, Row(list, source));
            // Just under the column names: inside the top edge zone of the rows on show.
            var edgeY = scroller.TranslatePoint(new Point(0, page.View.PinnedHeight + 8), win)!.Value.Y;
            var edge = new Point(start.X, edgeY);
            double CardTopOnScreen() => wrapper.TranslatePoint(
                new Point(0, ((TransformGroup)card.RenderTransform!).Children.OfType<TranslateTransform>().First().Y), win)!.Value.Y;

            win.MouseMove(start, RawInputModifiers.None);
            win.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            Frame();
            for (var i = 1; i <= 12; i++)
            {
                win.MouseMove(start + (edge - start) * (i / 12.0), RawInputModifiers.LeftMouseButton);
                Frame();
            }
            var offset0 = scroller.Offset.Y;
            // Held still until the page stops scrolling.
            var last = double.NaN;
            var still = 0;
            for (var i = 0; i < 300 && still < 8; i++)
            {
                Frame();
                still = Math.Abs(scroller.Offset.Y - last) < 0.01 ? still + 1 : 0;
                last = scroller.Offset.Y;
            }
            Frame(10);

            Assert.True(card.IsVisible);
            Assert.True(scroller.Offset.Y < offset0 - 10 * rowHeight, $"scrolled {offset0 - scroller.Offset.Y}");
            // Stopped with the first song right under the column names; the header did not open.
            Assert.Equal(listTop - page.View.PinnedHeight, scroller.Offset.Y, 1);
            Assert.True(page.View.IsFolded);
            Assert.Equal(page.View.PinnedHeight, LiquidReorder.SlotTop(list, 0, scroller)!.Value, 1);
            // The card is still under the pointer.
            Assert.InRange(CardTopOnScreen(), edgeY - grab - 4, edgeY - grab + 4);
            // The pointer is over the first song: the gap opened there.
            Assert.Equal(0, Motion(page.View)!.TargetIndex);
            Assert.Equal(rowHeight, Offset(Row(list, 0)), 1);

            win.MouseUp(edge, MouseButton.Left, RawInputModifiers.None);
            await Land(card, () => !ReferenceEquals(vm.Tracks[0], before[0]));

            var expected = before.ToList();
            expected.RemoveAt(source);
            expected.Insert(0, before[source]);
            Assert.Equal(string.Join(",", expected.Select(t => t.Title)), Order(vm));
            Assert.Equal(vm.Tracks.Select(t => t.Id), page.Playlist.TrackIds);
            Assert.True(page.Persistence.PlaylistSaves > 0);
            Assert.False(card.IsVisible);
            Assert.All(list.GetRealizedContainers(), c =>
            {
                Assert.Equal(1, c.Opacity);
                Assert.Equal(0, Offset(c));
            });
        }
        finally { win.Close(); }
    }

    /// <summary>Fifty songs scrolled to the end, a row near the bottom held and moved to the top edge
    /// until the page has scrolled well up (the held row far below), then to the bottom edge: the page
    /// scrolls back down, and the rows that come in at the bottom lie between the pointer and the
    /// held row, so they stand one row lower for the drag. Each row that comes into view (a new
    /// container, or a recycled one handed another song) shows at its place from its first frame:
    /// shifted when it must be, not unshifted and sliding over; only the held song's row is empty.
    /// The drop then lands where the gap is.</summary>
    [AvaloniaFact]
    public async Task RowsScrolledInMidDrag_TakeTheirPlaceAtOnce()
    {
        var page = await Mount(50);
        var (win, list, vm) = (page.Win, page.List, page.Vm);
        try
        {
            var card = page.View.FindControl<Border>("PlaylistDragPreview")!;
            var scroller = page.View.FindControl<ScrollViewer>("PageScrollViewer")!;
            scroller.Offset = new Vector(0, scroller.Extent.Height - scroller.Viewport.Height);
            for (var i = 0; i < 10; i++) Frame();
            var before = vm.Tracks.ToList();
            var rowHeight = Row(list, 45).Bounds.Height;
            // A row low on the page (above the playback island's room).
            var rowsBottom = scroller.Viewport.Height - TrackListKeys<PlaylistRow>.BottomInset;
            var low = scroller.TranslatePoint(new Point(0, rowsBottom - rowHeight), win)!.Value.Y;
            var source = Enumerable.Range(0, vm.PageTracks.Count)
                .Where(i => list.ContainerFromIndex(i) is { IsVisible: true })
                .OrderBy(i => Math.Abs(LiquidReorder.SlotTop(list, i, win)!.Value + rowHeight / 2 - low))
                .First();
            Assert.InRange(source, 40, 49);
            var start = Grip(win, Row(list, source));
            var top = new Point(start.X, scroller.TranslatePoint(new Point(0, page.View.PinnedHeight + 8), win)!.Value.Y);
            var bottom = new Point(start.X, scroller.TranslatePoint(new Point(0, rowsBottom - 8), win)!.Value.Y);

            win.MouseMove(start, RawInputModifiers.None);
            win.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            Frame();
            for (var i = 1; i <= 12; i++)
            {
                win.MouseMove(start + (top - start) * (i / 12.0), RawInputModifiers.LeftMouseButton);
                Frame();
            }
            // Up: the held row ends far below the rows on show.
            var offset0 = scroller.Offset.Y;
            for (var i = 0; i < 300 && offset0 - scroller.Offset.Y < 22 * rowHeight; i++) Frame();
            Assert.True(offset0 - scroller.Offset.Y >= 22 * rowHeight, $"scrolled up {offset0 - scroller.Offset.Y}");
            Assert.Null(list.ContainerFromIndex(source) is { IsVisible: true } held
                && LiquidReorder.SlotTop(list, source, scroller) is < 1000 ? held : null);

            // Then down: the rows between the pointer and the held row scroll in at the bottom.
            for (var i = 1; i <= 6; i++)
            {
                win.MouseMove(top + (bottom - top) * (i / 6.0), RawInputModifiers.LeftMouseButton);
                Frame();
            }
            var motion = Motion(page.View)!;
            var seen = new Dictionary<Control, int>();
            foreach (var c in list.GetRealizedContainers().Where(c => c.IsVisible)) seen[c] = list.IndexFromContainer(c);
            var scrolledIn = 0;
            var shiftedIn = 0;
            var misplaced = new List<string>();
            var offset1 = scroller.Offset.Y;
            for (var i = 0; i < 300 && scroller.Offset.Y - offset1 < 10 * rowHeight; i++)
            {
                Frame();
                foreach (var c in list.GetRealizedContainers())
                {
                    if (!c.IsVisible) continue;
                    var index = list.IndexFromContainer(c);
                    var isNew = !seen.TryGetValue(c, out var was) || was != index;
                    seen[c] = index;
                    if (!isNew || index < 0) continue;
                    scrolledIn++;
                    var goal = LiquidReorder.GapOffset(index, motion.SourceIndex, motion.TargetIndex, motion.Pitch);
                    if (goal != 0) shiftedIn++;
                    var shown = Offset(c);
                    if (Math.Abs(shown - goal) > 0.5 || (c.Opacity == 0) != (index == source))
                        misplaced.Add($"row {index}: at {shown:0.#} (its place {goal:0.#}), opacity {c.Opacity}");
                }
            }

            Assert.True(card.IsVisible);
            Assert.True(scroller.Offset.Y - offset1 >= 10 * rowHeight, $"scrolled down {scroller.Offset.Y - offset1}");
            Assert.True(shiftedIn >= 5, $"{scrolledIn} rows scrolled in, {shiftedIn} of them shifted");
            Assert.Empty(misplaced);

            var target = motion.TargetIndex;
            Assert.InRange(target, 1, source - 1);
            win.MouseUp(bottom, MouseButton.Left, RawInputModifiers.None);
            await Land(card, () => !ReferenceEquals(vm.Tracks[source], before[source]));
            var expected = before.ToList();
            expected.RemoveAt(source);
            expected.Insert(target, before[source]);
            Assert.Equal(string.Join(",", expected.Select(t => t.Title)), Order(vm));
            Assert.All(list.GetRealizedContainers(), c =>
            {
                Assert.Equal(1, c.Opacity);
                Assert.Equal(0, Offset(c));
            });
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task APlainClick_OrANonManualSort_OrAFilter_DoesNotLiftTheRow()
    {
        var page = await Mount(6);
        var (win, list, vm) = (page.Win, page.List, page.Vm);
        try
        {
            var card = page.View.FindControl<Border>("PlaylistDragPreview")!;
            var before = Order(vm);

            // A click.
            var p = Grip(win, Row(list, 2));
            win.MouseMove(p, RawInputModifiers.None);
            win.MouseDown(p, MouseButton.Left, RawInputModifiers.None);
            Frame();
            win.MouseUp(p, MouseButton.Left, RawInputModifiers.None);
            Frame(5);
            Assert.False(card.IsVisible);
            Assert.Equal(before, Order(vm));

            void Drag(int from, int to)
            {
                var a = Grip(win, Row(list, from));
                var b = Grip(win, Row(list, to));
                win.MouseMove(a, RawInputModifiers.None);
                win.MouseDown(a, MouseButton.Left, RawInputModifiers.None);
                for (var i = 1; i <= 8; i++)
                {
                    win.MouseMove(a + (b - a) * (i / 8.0), RawInputModifiers.LeftMouseButton);
                    Frame();
                    Assert.False(card.IsVisible);
                }
                win.MouseUp(b, MouseButton.Left, RawInputModifiers.None);
                Frame(10);
            }

            // Sorted by title (not the playlist's order): nothing is lifted, the saved order stays.
            vm.SetSortCommand.Execute("Title");
            Frame(3);
            Drag(4, 1);
            Assert.Equal(before, string.Join(",", page.Playlist.TrackIds.Select(id => vm.Tracks.First(t => t.Id == id).Title)));
            vm.SetSortCommand.Execute("Manual");
            Frame(3);

            // A filter typed: nothing is lifted either.
            vm.FilterText = "t";
            Frame(3);
            Drag(4, 1);
            vm.FilterText = string.Empty;
            Frame(3);
            Assert.Equal(before, Order(vm));
        }
        finally { win.Close(); }
    }
}
