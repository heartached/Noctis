using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-17 (Luwi): "dedicated arrow icons next to the words 'Ascending' and 'Descending'".
/// Every sort menu's direction rows (Albums, Songs, Artists, Genres) carry an arrow after the
/// word (up for Ascending, down for Descending) and keep the check of the picked direction in
/// the icon slot, in line with the sort keys' checks above them; their accessible name is the
/// word alone.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class SortMenuArrows1218Tests
{
    private static void Navigate(Noctis.ViewModels.MainWindowViewModel vm, string key) =>
        typeof(Noctis.ViewModels.MainWindowViewModel).GetMethod("Navigate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(vm, [key]);

    /// <summary>The direction rows of every menu flyout on the window's buttons.</summary>
    private static List<(Button Owner, MenuItem Row)> DirectionRows(Window win, string key) =>
        win.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Flyout is MenuFlyout)
            .SelectMany(b => ((MenuFlyout)b.Flyout!).Items.OfType<MenuItem>().Select(i => (b, i)))
            .Where(p => AutomationProperties.GetName(p.i) == Loc.T(key))
            .ToList();

    [AvaloniaFact]
    public void EveryDirectionRow_HasItsArrowAfterTheWord_AndTheCheckInTheIconSlot()
    {
        var persistence = new LyricsPanelDockTests.MemorySettingsPersistence();
        using var b = LyricsPanelDockTests.Start(persistence, 1366, 768);
        var app = Application.Current!;
        Assert.True(app.TryGetResource("MenuLineArrowUp", null, out var up));
        Assert.True(app.TryGetResource("MenuLineArrowDown", null, out var down));

        foreach (var (key, arrow) in new[] { ("Main.Ascending", up), ("Main.Descending", down) })
        {
            var rows = DirectionRows(b.Window, key);
            // Albums, Songs, Artists, Genres.
            Assert.Equal(4, rows.Count);
            foreach (var (_, row) in rows)
            {
                var header = Assert.IsType<StackPanel>(row.Header);
                Assert.Equal(Avalonia.Layout.Orientation.Horizontal, header.Orientation);
                Assert.Equal(Loc.T(key), Assert.IsType<TextBlock>(header.Children[0]).Text);
                Assert.Same(arrow, Assert.IsType<LineIcon>(header.Children[1]).Data);
                var check = Assert.IsType<LineIcon>(row.Icon);
                Assert.Contains("mv2-check", check.Classes);
            }
        }
    }

    /// <summary>Real Skia (NOCTIS_TEST_SKIA=1): the Albums sort menu open under Year (the direction
    /// rows enabled), left to right and right to left; NOCTIS_1218_SHOTS names a folder for the
    /// pictures. The arrow sits after the word in reading order, in both directions.</summary>
    [AvaloniaFact]
    public async System.Threading.Tasks.Task AlbumsSortMenu_DrawsTheArrows()
    {
        if (!HeadlessTestApp.RealRendering) return; // needs real Skia drawing
        var persistence = new LyricsPanelDockTests.MemorySettingsPersistence();
        using var b = LyricsPanelDockTests.Start(persistence, 1366, 768);
        Navigate(b.Vm, "albums");
        ArtistAboutSheetTests.Pump(6);
        var (owner, ascending) = DirectionRows(b.Window, "Main.Ascending")
            .First(p => Equals(p.Row.CommandParameter, "ascending"));
        // Year: the direction rows are enabled (under Default they are greyed).
        var top0 = owner.DataContext!;
        ((System.Windows.Input.ICommand)top0.GetType().GetProperty("AlbumSortCommand")!.GetValue(top0)!).Execute("year");
        ArtistAboutSheetTests.Pump(4);
        var flyout = (MenuFlyout)owner.Flyout!;
        var shots = Environment.GetEnvironmentVariable("NOCTIS_1218_SHOTS");

        foreach (var flow in new[] { FlowDirection.LeftToRight, FlowDirection.RightToLeft })
        {
            b.Window.FlowDirection = flow;
            ArtistAboutSheetTests.Pump(4);
            flyout.ShowAt(owner);
            for (var i = 0; i < 20; i++)
            {
                await System.Threading.Tasks.Task.Delay(16);
                ArtistAboutSheetTests.Pump(1);
            }
            Assert.True(flyout.IsOpen);
            Assert.True(ascending.IsEffectivelyEnabled);
            var top = TopLevel.GetTopLevel(ascending)!;
            using (var frame = top.CaptureRenderedFrame()!)
            {
                if (shots is { Length: > 0 })
                    frame.Save(Path.Combine(shots, $"albums-sort-{(flow == FlowDirection.LeftToRight ? "ltr" : "rtl")}.png"));
            }
            var header = (StackPanel)ascending.Header!;
            var word = header.Children[0].TranslatePoint(new Point(header.Children[0].Bounds.Width / 2, 0), top)!.Value.X;
            var arrow = header.Children[1].TranslatePoint(new Point(header.Children[1].Bounds.Width / 2, 0), top)!.Value.X;
            Assert.True(header.Children[1].IsEffectivelyVisible);
            // After the word in reading order: right of it left to right, left of it right to left.
            Assert.True(flow == FlowDirection.LeftToRight ? arrow > word : arrow < word, $"word at {word}, arrow at {arrow}");
            flyout.Hide();
            for (var i = 0; i < 30 && flyout.IsOpen; i++)
            {
                await System.Threading.Tasks.Task.Delay(16);
                ArtistAboutSheetTests.Pump(1);
            }
            for (var i = 0; i < 15; i++)
            {
                await System.Threading.Tasks.Task.Delay(16);
                ArtistAboutSheetTests.Pump(1);
            }
        }
    }
}
