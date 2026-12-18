using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-18: "make the top where it says Albums center/middle and small just like apple
/// music", then "a tiny bit bigger". The top bar's title is 15 px SemiBold in the middle of the whole bar (it was 22 px
/// Bold at the left), with the same room kept free at both ends so it never runs under the
/// corner buttons.
/// </summary>
public class TopBarTitleCentre1218Tests
{
    private static Rect InWindow(Visual v, Window w) =>
        new Rect(v.Bounds.Size).TransformToAABB(v.TransformToVisual(w)!.Value);

    private static TextBlock Title(TopBarView bar) =>
        bar.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("bar-title") && t.IsEffectivelyVisible);

    [AvaloniaTheory]
    [InlineData("home", 1280)]
    [InlineData("songs", 1280)]
    [InlineData("albums", 1280)]
    [InlineData("songs", 800)]
    public void Title_IsSmall_InTheMiddleOfTheBar_AndClearOfTheCornerButtons(string page, int width)
    {
        using var b = ArtistAboutSheetTests.Start(width, 800);
        b.Window.Width = width;
        b.Window.Height = 800;
        ArtistAboutSheetTests.PumpUntilStartedUp(b.Window);
        FullScreenWindowButtonsShotsTests.Open(b, page);
        ArtistAboutSheetTests.PumpFor(300);

        var row = ArtistAboutSheetTests.Named<Grid>(b, "TopBarRow");
        var corner = ArtistAboutSheetTests.Named<StackPanel>(b, "CornerActions");
        var bar = b.Window.GetVisualDescendants().OfType<TopBarView>().First();
        var title = Title(bar);
        Assert.False(string.IsNullOrEmpty(title.Text));
        Assert.Equal(15, title.FontSize);
        Assert.Equal(FontWeight.SemiBold, title.FontWeight);

        var rowBox = InWindow(row, b.Window);
        var titleBox = InWindow(title, b.Window);
        var cornerBox = InWindow(corner, b.Window);
        // The bar: 48 px, and no line under it (owner 12-18: "remove the line and move the contents
        // just a bit more higher").
        Assert.Equal(48, rowBox.Height, 0.5);
        Assert.DoesNotContain(row.Children.OfType<Border>(), x => x.Height == 1 && x.IsVisible);
        Assert.True(Math.Abs(titleBox.Center.X - rowBox.Center.X) <= 0.75,
            $"{page} at {width}: title middle {titleBox.Center.X:0.##}, bar middle {rowBox.Center.X:0.##}");
        Assert.True(titleBox.Right <= cornerBox.Left, $"{page} at {width}: title {titleBox} under the corner {cornerBox}");
        // The room kept at each end is what the corner takes (the system title bar: nothing at the left).
        Assert.Equal(corner.Bounds.Width + corner.Margin.Right, bar.SideInset, 0.5);

        // Songs: its summary sits under the title, centred with it.
        if (page == "songs")
        {
            var summary = bar.GetVisualDescendants().OfType<TextBlock>()
                .First(t => !t.Classes.Contains("bar-title") && t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text));
            var summaryBox = InWindow(summary, b.Window);
            Assert.True(summaryBox.Top >= titleBox.Bottom - 0.5);
            Assert.True(Math.Abs(summaryBox.Center.X - rowBox.Center.X) <= 0.75);
            Assert.True(summaryBox.Right <= cornerBox.Left);
        }
    }

    /// <summary>A title too long for the room between the two ends trims; it does not slide
    /// under the buttons or off the middle.</summary>
    [AvaloniaFact]
    public void LongTitle_Trims_BetweenTheEnds()
    {
        using var b = ArtistAboutSheetTests.Start(800, 800);
        b.Window.Width = 800;
        b.Window.Height = 800;
        ArtistAboutSheetTests.PumpUntilStartedUp(b.Window);
        FullScreenWindowButtonsShotsTests.Open(b, "songs");
        ArtistAboutSheetTests.PumpFor(300);
        b.Vm.TopBar.CurrentTabName = new string('W', 200);
        ArtistAboutSheetTests.PumpFor(200);

        var row = ArtistAboutSheetTests.Named<Grid>(b, "TopBarRow");
        var corner = ArtistAboutSheetTests.Named<StackPanel>(b, "CornerActions");
        var bar = b.Window.GetVisualDescendants().OfType<TopBarView>().First();
        var title = Title(bar);
        var rowBox = InWindow(row, b.Window);
        var titleBox = InWindow(title, b.Window);
        var cornerBox = InWindow(corner, b.Window);
        // Trimmed to the room between the two ends (the bar's own 12 px padding each side).
        Assert.Equal(200, title.Text!.Length);
        var room = rowBox.Width - 2 * bar.SideInset - 24;
        Assert.True(titleBox.Width > room - 30 && titleBox.Width <= room + 0.5, $"title {titleBox.Width:0.#} wide in {room:0.#}");
        Assert.True(titleBox.Right <= cornerBox.Left + 0.5, $"title {titleBox} under the corner {cornerBox}");
        Assert.True(titleBox.Left >= rowBox.Left + bar.SideInset - 0.5);
        Assert.True(Math.Abs(titleBox.Center.X - rowBox.Center.X) <= 0.75);
    }
}
