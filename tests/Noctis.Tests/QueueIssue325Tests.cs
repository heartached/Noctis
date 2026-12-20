using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
/// GitHub #325 (enoversum, 1.8.0): a multi-selection dragged in the queue panel showed only the
/// held row on the card; the other selected rows read as empty space under it (the gap the
/// block opens, GitHub #246, with nothing drawn in it). The card now carries every selected row,
/// in queue order, each over the slot it will land in.
///
/// The real queue panel of a shown MainWindow, driven through its own pointer and key handlers
/// (headless mouse and keyboard input). MainWindowViewModel needs the whole app to build, so the
/// window gets an uninitialized one holding a real PlayerViewModel (the queue code reads only
/// Player), and the selection the window's start-up would make (it skips without a full VM).
/// </summary>
public class QueueIssue325Tests
{
    private static Track Trk(int i) => new()
    {
        Id = Guid.NewGuid(),
        Title = $"Song {i:00}",
        Artist = "Rob Dougan",
        Album = "Album " + i,
        FilePath = $"C:/m/{i}.mp3",
        Duration = TimeSpan.FromSeconds(200 + i),
    };

    private sealed record Panel(MainWindow Main, ListBox List, Border Card, Grid Wrapper, PlayerViewModel Player,
        QueueRowSelection<Track> Selection);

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

    private static async Task<Panel> Mount(int songs = 16, int playedFirst = 0, bool keepPlayed = false, double height = 1400,
        bool withSettings = false)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(),
            new FakeAnimatedCoverService());
        player.KeepPlayedInQueue = keepPlayed;
        player.ReplaceQueueAndPlay(Enumerable.Range(0, songs + 1).Select(Trk).ToList(), 0);
        for (var i = 0; i < playedFirst; i++) player.NextCommand.Execute(null);

        var vm = (MainWindowViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
        typeof(MainWindowViewModel).GetField("<Player>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, player);
        // The window's key handlers read the shortcuts from Settings.
        if (withSettings)
            typeof(MainWindowViewModel).GetField("<Settings>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(vm, new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog()));

        var main = new MainWindow { Width = 1200, Height = height };
        main.Show();
        Frame(2);
        main.DataContext = vm;

        var drawer = main.FindControl<Border>("QueuePopupPanel")!;
        drawer.Transitions = null;
        drawer.IsVisible = true;
        drawer.Opacity = 1;
        drawer.RenderTransform = null;
        var list = main.FindControl<ListBox>("QueuePopupListBox")!;
        // What InitializeOnLoadedAsync wires for the queue rows (it needs a whole VM).
        var selection = new QueueRowSelection<Track>(player.QueueRows);
        typeof(MainWindow).GetField("_queueSelection", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, selection);
        typeof(MainWindow).GetField("_queuePopupPanel", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, drawer);
        list.ContainerPrepared += (_, e) =>
        {
            QueuePanelRows.Stamp(list, e.Container, e.Index, player);
            e.Container.Classes.Set("ctrl-selected", selection.Contains(e.Index));
        };
        player.QueueRows.CollectionChanged += (_, e) => selection.Apply(e);

        var want = Math.Min(player.QueueRows.Count, height >= 1400 ? 17 : 8);
        for (var i = 0; i < 300 && list.GetRealizedContainers().Count() < want; i++)
        {
            Frame();
            await Task.Delay(1);
        }
        Frame(3);
        Assert.True(list.GetRealizedContainers().Count() >= want,
            $"the queue rows were not realized ({list.GetRealizedContainers().Count()} of {want}, list {list.Bounds})");
        return new Panel(main, list, main.FindControl<Border>("QueueDragPreview")!, main.FindControl<Grid>("QueueListWrapper")!,
            player, selection);
    }

    /// <summary>Closing saves the window's placement through the VM: the stand-in has none.</summary>
    private static void Close(Panel p)
    {
        p.Main.DataContext = null;
        p.Main.Close();
    }

    private static ListBoxItem Row(ListBox list, int index) => (ListBoxItem)list.ContainerFromIndex(index)!;

    /// <summary>A point on the row's cover (not on the artist link).</summary>
    private static Point Grip(Window win, ListBox list, int index)
    {
        var row = Row(list, index);
        return row.TranslatePoint(new Point(40, row.Bounds.Height / 2), win)!.Value;
    }

    private static double Offset(Control row) => row.RenderTransform is TranslateTransform t ? t.Y : 0;

    private static void Click(Window win, ListBox list, int row, RawInputModifiers mods)
    {
        var p = Grip(win, list, row);
        win.MouseMove(p, mods);
        win.MouseDown(p, MouseButton.Left, mods);
        Frame();
        win.MouseUp(p, MouseButton.Left, mods);
        Frame();
    }

    private static void Select(Panel p, params int[] rows)
    {
        Click(p.Main, p.List, rows[0], RawInputModifiers.None);
        foreach (var r in rows.Skip(1)) Click(p.Main, p.List, r, RawInputModifiers.Control);
        Assert.Equal(rows.Order(), p.Selection.Snapshot());
    }

    /// <summary>Presses row <paramref name="from"/> and moves the pointer onto row
    /// <paramref name="over"/>'s place (same spot in the row), then holds still.</summary>
    private static Point DragOver(Panel p, int from, int over)
    {
        var start = Grip(p.Main, p.List, from);
        var end = Grip(p.Main, p.List, over);
        p.Main.MouseMove(start, RawInputModifiers.None);
        p.Main.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        Frame();
        for (var i = 1; i <= 12; i++)
        {
            p.Main.MouseMove(start + (end - start) * (i / 12.0), RawInputModifiers.LeftMouseButton);
            Frame();
        }
        Frame(30); // held still: the card has caught up, the rows have slid
        return end;
    }

    private static async Task Drop(Panel p, Point at)
    {
        p.Main.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        for (var i = 0; i < 40 && p.Card.IsVisible; i++)
        {
            await Task.Delay(16);
            Frame();
        }
        Frame(2);
    }

    /// <summary>The card's visible title line for <paramref name="track"/>, or null.</summary>
    private static TextBlock? CardTitle(Border card, Track track) =>
        card.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Text == track.Title && t.IsEffectivelyVisible && t.Bounds.Width > 1);

    private static TextBlock RowTitle(ListBoxItem row) =>
        row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("one-line-explicit-title"));

    private static double CentreY(Visual v, Visual space) =>
        v.TranslatePoint(new Point(0, v.Bounds.Height / 2), space)!.Value.Y;

    /// <summary>
    /// The drag on screen: the card carries every row of <paramref name="block"/> (their tracks
    /// <paramref name="tracks"/>, queue order), and each sits over its own slot of the gap
    /// (rows landAt .. landAt + n - 1 of the list as laid out), where the title line of a list
    /// row in that slot would be. No slot of the gap is left with nothing drawn in it.
    /// </summary>
    private static void AssertCardFillsTheGap(Panel p, IReadOnlyList<Track> tracks, int landAt)
    {
        Assert.True(p.Card.IsVisible, "no drag card");
        // Where a row's title sits inside its slot (the same in every row).
        var sample = Row(p.List, landAt);
        var titleInSlot = CentreY(RowTitle(sample), sample);
        var pitch = sample.Bounds.Height + 2;
        for (var k = 0; k < tracks.Count; k++)
        {
            var title = CardTitle(p.Card, tracks[k]);
            Assert.True(title != null,
                $"the card does not show selected song {k + 1} of {tracks.Count} ({tracks[k].Title}); it shows: "
                + string.Join(" | ", p.Card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text)));
            var slotTop = LiquidReorder.SlotTop(p.List, landAt + k, p.Wrapper);
            Assert.True(slotTop != null, $"slot {landAt + k} is not realized");
            var expected = slotTop!.Value + titleInSlot;
            var actual = CentreY(title!, p.Wrapper);
            Assert.True(Math.Abs(actual - expected) <= 2.5,
                $"song {k + 1} ({tracks[k].Title}) shows at {actual:0.0}, its slot's title line is at {expected:0.0} (pitch {pitch:0.0})");
        }
        // The card spans exactly the gap: from the first slot's row top to the last one's bottom.
        var cardTop = p.Card.TranslatePoint(default, p.Wrapper)!.Value.Y;
        var cardBottom = p.Card.TranslatePoint(new Point(0, p.Card.Bounds.Height), p.Wrapper)!.Value.Y;
        var gapTop = LiquidReorder.SlotTop(p.List, landAt, p.Wrapper)!.Value;
        var gapBottom = LiquidReorder.SlotTop(p.List, landAt + tracks.Count - 1, p.Wrapper)!.Value + pitch;
        Assert.InRange(cardTop, gapTop - 3, gapTop + 4);
        Assert.InRange(cardBottom, gapBottom - 6, gapBottom + 1);
    }

    /// <summary>Every lifted row is hidden, every other row sits at the slot the move gives it.</summary>
    private static void AssertGap(Panel p, int[] block, int landAt, double pitch)
    {
        foreach (var c in p.List.GetRealizedContainers())
        {
            var i = p.List.IndexFromContainer(c);
            if (i < 0) continue;
            if (block.Contains(i))
            {
                Assert.Equal(0, c.Opacity);
                continue;
            }
            Assert.Equal(1, c.Opacity);
            Assert.InRange(Offset(c), LiquidReorder.BlockGapOffset(i, block, landAt, pitch) - 0.5,
                LiquidReorder.BlockGapOffset(i, block, landAt, pitch) + 0.5);
        }
    }

    /// <summary>The order the drop must make: the others in order, the block at landAt.</summary>
    private static List<Track> Expected(IReadOnlyList<Track> before, int[] block, int landAt)
    {
        var rest = before.Where((_, i) => !block.Contains(i)).ToList();
        rest.InsertRange(landAt, block.Select(i => before[i]));
        return rest;
    }

    private static void AssertSettled(Panel p)
    {
        Assert.False(p.Card.IsVisible);
        Assert.All(p.List.GetRealizedContainers(), c =>
        {
            Assert.Equal(1, c.Opacity);
            Assert.Equal(0, Offset(c));
        });
    }

    [Fact]
    public void LiftScale_OnATallCard_GrowsByARowCardsDips()
    {
        Assert.Equal(1.035, LiquidReorder.HeightScale(1.035, 56), 6);
        Assert.Equal(1.035, LiquidReorder.HeightScale(1.035, LiquidReorder.FullScaleHeight), 6);
        var h = 4 * 60.0;
        Assert.Equal(LiquidReorder.FullScaleHeight * 0.035, h * (LiquidReorder.HeightScale(1.035, h) - 1), 6);
        Assert.Equal(1, LiquidReorder.HeightScale(1, h));
    }

    /// <summary>The issue's steps: rows 2, 5 and 9 picked with Ctrl+Click, the middle one held and
    /// moved down over row 12. All three songs show on the card, in order, each over its slot of the
    /// gap (no empty band under the held one), and the drop lands them there, in order, still selected.</summary>
    [AvaloniaFact]
    public async Task NonAdjacentSelection_DraggedDown_ShowsEverySong_AndLandsWhereItShows()
    {
        var p = await Mount();
        try
        {
            Select(p, 2, 5, 9);
            var before = p.Player.QueueRows.ToList();
            var block = new[] { 2, 5, 9 };
            var pitch = Row(p.List, 1).Bounds.Height + 2;
            var at = DragOver(p, 5, 12);
            // The held row (second of three) is under the pointer at 12, so the block lands at 11.
            const int landAt = 11;
            AssertGap(p, block, landAt, pitch);
            AssertCardFillsTheGap(p, block.Select(i => before[i]).ToList(), landAt);
            // Each carried row is a whole row: its cover and its artist line too; the count stays.
            var shown = p.Card.GetVisualDescendants().Where(v => v.IsEffectivelyVisible).ToList();
            Assert.Equal(3, shown.OfType<TextBlock>().Count(t => t.Text == "Rob Dougan"));
            Assert.Equal(3, shown.OfType<Noctis.Controls.CachedImage>().Count());
            Assert.True(p.Main.FindControl<Border>("QueueDragCount")!.IsVisible);

            await Drop(p, at);
            Assert.Equal(Expected(before, block, landAt), p.Player.QueueRows);
            Assert.Equal(new[] { 11, 12, 13 }, p.Selection.Snapshot());
            // The carried rows leave the card with it: the next one-row drag is that row alone.
            Assert.Single(p.Main.FindControl<StackPanel>("QueueDragRows")!.Children);
            AssertSettled(p);
        }
        finally { Close(p); }
    }

    /// <summary>The first and the last row selected, the last held and moved up over row 3.</summary>
    [AvaloniaFact]
    public async Task FirstAndLastRow_DraggedUp_ShowBoth_AndLand()
    {
        var p = await Mount();
        try
        {
            var last = p.Player.QueueRows.Count - 1;
            Select(p, last, 0); // the held row not clicked last (a second press there is a double-click)
            var before = p.Player.QueueRows.ToList();
            var block = new[] { 0, last };
            var pitch = Row(p.List, 1).Bounds.Height + 2;
            var at = DragOver(p, last, 3);
            const int landAt = 2; // the held row is the block's second: under the pointer at 3
            AssertGap(p, block, landAt, pitch);
            AssertCardFillsTheGap(p, block.Select(i => before[i]).ToList(), landAt);

            await Drop(p, at);
            Assert.Equal(Expected(before, block, landAt), p.Player.QueueRows);
            AssertSettled(p);
        }
        finally { Close(p); }
    }

    /// <summary>The first row held of a block taken from the middle, moved to the top.</summary>
    [AvaloniaFact]
    public async Task Block_DraggedToTheTop_ShowsEverySong_AndLands()
    {
        var p = await Mount();
        try
        {
            Select(p, 6, 7, 8, 10);
            var before = p.Player.QueueRows.ToList();
            var block = new[] { 6, 7, 8, 10 };
            var pitch = Row(p.List, 1).Bounds.Height + 2;
            var at = DragOver(p, 6, 0);
            AssertGap(p, block, 0, pitch);
            AssertCardFillsTheGap(p, block.Select(i => before[i]).ToList(), 0);

            await Drop(p, at);
            Assert.Equal(Expected(before, block, 0), p.Player.QueueRows);
            Assert.Equal(new[] { 0, 1, 2, 3 }, p.Selection.Snapshot());
            AssertSettled(p);
        }
        finally { Close(p); }
    }

    /// <summary>A one-row drag is as before: the card is that one row, over its slot.</summary>
    [AvaloniaFact]
    public async Task OneRowDrag_TheCardIsTheOneRow()
    {
        var p = await Mount();
        try
        {
            var before = p.Player.QueueRows.ToList();
            var pitch = Row(p.List, 1).Bounds.Height + 2;
            var at = DragOver(p, 4, 9);
            AssertCardFillsTheGap(p, new[] { before[4] }, 9);
            Assert.Equal(1, p.Card.GetVisualDescendants().OfType<TextBlock>()
                .Count(t => t.IsEffectivelyVisible && before.Any(s => s.Title == t.Text)));
            Assert.Equal(-pitch, Offset(Row(p.List, 9)), 1);
            Assert.False(p.Main.FindControl<Border>("QueueDragCount")!.IsVisible);

            await Drop(p, at);
            var expected = before.ToList();
            expected.RemoveAt(4);
            expected.Insert(9, before[4]);
            Assert.Equal(expected, p.Player.QueueRows);
            AssertSettled(p);
        }
        finally { Close(p); }
    }

    /// <summary>Esc during a selection drag cancels it: the card goes, the rows come back, nothing
    /// moves on the release and the selection stays as it was. (Before, Esc cleared the selection
    /// under the drag, and the drop then moved the held row alone, not the block it showed.)</summary>
    [AvaloniaFact]
    public async Task Escape_CancelsTheDrag_NothingMoves_TheSelectionStays()
    {
        var p = await Mount(withSettings: true);
        try
        {
            Select(p, 2, 5, 9);
            var before = p.Player.QueueRows.ToList();
            var at = DragOver(p, 5, 12);
            Assert.True(p.Card.IsVisible);

            p.Main.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
            Frame(20); // the rows' 0.15 s fade back in
            Assert.False(p.Card.IsVisible);
            AssertSettled(p);

            // Still held: moving and letting go does nothing.
            p.Main.MouseMove(at + new Point(0, -40), RawInputModifiers.LeftMouseButton);
            Frame(3);
            Assert.False(p.Card.IsVisible);
            await Drop(p, at + new Point(0, -40));
            Assert.Equal(before, p.Player.QueueRows);
            Assert.Equal(new[] { 2, 5, 9 }, p.Selection.Snapshot());
            AssertSettled(p);
        }
        finally { Close(p); }
    }

    /// <summary>Keep Played Songs on: two played songs and an Up Next one selected, moved down past
    /// the playing row, which stays out of the block. The card shows the three; the drop lands them
    /// in the order the gap showed and the playing song is still the playing song.</summary>
    [AvaloniaFact]
    public async Task KeepPlayedSongs_BlockAcrossThePlayingRow_ShowsEverySong_AndLands()
    {
        var p = await Mount(songs: 16, playedFirst: 4, keepPlayed: true);
        try
        {
            var current = p.Player.QueueCurrentRow;
            Assert.Equal(4, current);
            var playing = p.Player.CurrentTrack;
            // Ctrl+Click on the playing row too: it never joins the dragged block.
            Select(p, 1, 2, 4, 7);
            var before = p.Player.QueueRows.ToList();
            var block = new[] { 1, 2, 7 };
            var pitch = Row(p.List, 1).Bounds.Height + 2;
            var at = DragOver(p, 2, 10);
            const int landAt = 9; // held row is the block's second
            AssertGap(p, block, landAt, pitch);
            AssertCardFillsTheGap(p, block.Select(i => before[i]).ToList(), landAt);

            await Drop(p, at);
            var rows = p.Player.QueueRows.ToList();
            // The block is together, in order, where the card showed it.
            Assert.Equal(block.Select(i => before[i]), rows.Skip(landAt).Take(3));
            Assert.Same(playing, p.Player.CurrentTrack);
            Assert.Equal(before.Count, rows.Count);
            AssertSettled(p);
        }
        finally { Close(p); }
    }

    /// <summary>Held at the list's bottom edge the list scrolls (GitHub #246) with the whole block
    /// still on the card under the pointer; the drop lands it where it shows.</summary>
    [AvaloniaFact]
    public async Task EdgeScroll_KeepsTheWholeBlockOnTheCard()
    {
        var p = await Mount(songs: 40, height: 900);
        try
        {
            Select(p, 3, 1);
            var before = p.Player.QueueRows.ToList();
            var scroller = p.List.FindDescendantOfType<ScrollViewer>()!;
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height + 200, "the queue must be taller than the panel");
            var start = Grip(p.Main, p.List, 3);
            var bottom = p.List.TranslatePoint(new Point(40, p.List.Bounds.Height - 6), p.Main)!.Value;
            p.Main.MouseMove(start, RawInputModifiers.None);
            p.Main.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            Frame();
            for (var i = 1; i <= 12; i++)
            {
                p.Main.MouseMove(start + (bottom - start) * (i / 12.0), RawInputModifiers.LeftMouseButton);
                Frame();
            }
            for (var i = 0; i < 40 && scroller.Offset.Y < 300; i++) Frame();
            Assert.True(scroller.Offset.Y > 100, $"no edge scroll ({scroller.Offset.Y})");
            // Back up out of the edge so the scroll stops, onto the place of a row in the middle of
            // the list as it now lies (its layout slot, the rows are shifted around the gap), and hold.
            var middle = p.List.TranslatePoint(new Point(0, p.List.Bounds.Height / 2), p.Main)!.Value.Y;
            p.Main.MouseMove(new Point(bottom.X, middle), RawInputModifiers.LeftMouseButton);
            Frame(5);
            var over = p.List.GetRealizedContainers().Select(c => p.List.IndexFromContainer(c)).Where(i => i > 3)
                .OrderBy(i => Math.Abs(LiquidReorder.SlotTop(p.List, i, p.Main)!.Value + 30 - middle)).First();
            var hold = new Point(bottom.X, LiquidReorder.SlotTop(p.List, over, p.Main)!.Value + Row(p.List, over).Bounds.Height / 2);
            var scrolledAt = scroller.Offset.Y;
            p.Main.MouseMove(hold, RawInputModifiers.LeftMouseButton);
            Frame(30);
            Assert.True(scroller.Offset.Y == scrolledAt, $"scrolled on {scrolledAt} -> {scroller.Offset.Y}");

            var liquid = (LiquidReorder)typeof(MainWindow).GetField("_queueLiquid", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(p.Main)!;
            var landAt = liquid.TargetIndex;
            // The held row (the block's second) is under the pointer, over that row's place.
            Assert.Equal(over - 1, landAt);
            Assert.True(landAt > 5, $"landAt {landAt}");
            AssertCardFillsTheGap(p, new[] { before[1], before[3] }, landAt);

            await Drop(p, hold);
            Assert.Equal(Expected(before, new[] { 1, 3 }, landAt), p.Player.QueueRows);
            AssertSettled(p);
        }
        finally { Close(p); }
    }
}
