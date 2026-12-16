using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-30 ("fix this latest release ui placement inside of the artist page"): the Latest
/// Release block on the Overview lined up with nothing (its title 2 px off Top Songs', the cover
/// 3 px above the first row and ending in the middle of the fourth, an empty column under it).
/// Every edge now lies on a neighbour's; these pin it at several widths and list lengths.
/// </summary>
public class ArtistOverviewLayoutTests
{
    private readonly ITestOutputHelper _o;
    public ArtistOverviewLayoutTests(ITestOutputHelper o) => _o = o;

    private sealed record Box(double Left, double Top, double Right, double Bottom);

    private static Box At(Visual v, Visual root)
    {
        var p = v.TranslatePoint(default, root)!.Value;
        return new Box(p.X, p.Y, p.X + v.Bounds.Width, p.Y + v.Bounds.Height);
    }

    private static List<Button> Rows(ArtistDetailView view) => view.GetVisualDescendants().OfType<Button>()
        .Where(b => b.Classes.Contains("song-row") && b.IsEffectivelyVisible && b.FindAncestorOfType<ItemsControl>()?.Name == "PopularList").ToList();

    /// <summary>The visible bottom of the shown stat tiles (their own 8 px margin below excluded).</summary>
    private static double TilesBottom(ArtistDetailView view, Window win) => view.GetVisualDescendants().OfType<Border>()
        .Where(b => b.Classes.Contains("library-stat") && b.IsEffectivelyVisible).Max(b => At(b, win).Bottom);

    private (ArtistDetailView View, Window Win) Mount(int windowWidth, int songs, bool latest = true)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var dir = Path.Combine(Path.GetTempPath(), "artist-layout-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var (view, win, _) = ArtistOverviewShotsTests.Mount(
            new ArtistOverviewShotsTests.Scene("t", WindowWidth: windowWidth, Songs: songs, Latest: latest), dir);
        win.UpdateLayout();
        return (view, win);
    }

    [AvaloniaTheory]
    [InlineData(1890)]
    [InlineData(1500)]
    [InlineData(1265)] // About stacked under the other two
    public void FullList_CoverIsTheRows_TitlesShareALine_TilesRunUnderBoth(int width)
    {
        var (view, win) = Mount(width, songs: 5);
        try
        {
            var rows = Rows(view);
            Assert.Equal(5, rows.Count);
            var first = At(rows[0], win);
            var last = At(rows[^1], win);
            var cover = At(view.FindControl<Button>("LatestCover")!, win);
            _o.WriteLine($"rows {first.Top}..{last.Bottom}, cover {cover.Top}..{cover.Bottom}");
            Assert.Equal(first.Top, cover.Top, 0.5);
            Assert.Equal(last.Bottom, cover.Bottom, 0.5);
            Assert.Equal(cover.Right - cover.Left, cover.Bottom - cover.Top, 0.5); // square

            // Both section titles on one line (same font, same box: same baseline).
            var topSongs = view.FindControl<Grid>("TopSongsHeader")!.Children.OfType<TextBlock>().Single();
            var latest = view.FindControl<TextBlock>("LatestReleaseTitle")!;
            Assert.Equal(At(topSongs, win).Top, At(latest, win).Top, 0.5);
            Assert.Equal(At(topSongs, win).Bottom, At(latest, win).Bottom, 0.5);

            // The facts start on the cover's top, Play ends on its bottom.
            Assert.Equal(cover.Top, At(view.FindControl<StackPanel>("LatestReleaseInfo")!, win).Top, 0.5);
            Assert.Equal(cover.Bottom, At(view.FindControl<Button>("LatestPlay")!, win).Bottom, 0.5);

            // The tiles run under the rows and the release: nothing empty under the cover.
            Assert.True(view.FindControl<ContentControl>("StatTilesSpanning")!.IsVisible);
            Assert.False(view.FindControl<ContentControl>("StatTilesUnderSongs")!.IsVisible);
            var tiles = view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("library-stat") && b.IsEffectivelyVisible).ToList();
            var text = At(view.FindControl<Grid>("LatestReleaseText")!, win);
            Assert.Equal(first.Left, At(tiles[0], win).Left, 0.5);
            Assert.Equal(text.Right, At(tiles[^1], win).Right, 0.5);

            // The About card's top is the rows' top beside the other two; stacked, it spans the row.
            var about = At(view.FindControl<Border>("AboutCard")!, win);
            if (view.FindControl<Grid>("OverviewTopRow")!.Classes.Contains("stacked"))
            {
                Assert.Equal(first.Left, about.Left, 0.5);
                Assert.Equal(text.Right, about.Right, 0.5);
            }
            else
                Assert.Equal(first.Top, about.Top, 0.5);
        }
        finally { win.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(1890, 4)]
    [InlineData(1890, 3)]
    [InlineData(1265, 3)]
    [InlineData(1890, 2)]
    public void ShortList_TilesStayUnderTheRows_CoverEndsOnTheTiles(int width, int songs)
    {
        var (view, win) = Mount(width, songs);
        try
        {
            var rows = Rows(view);
            Assert.Equal(songs, rows.Count);
            Assert.False(view.FindControl<ContentControl>("StatTilesSpanning")!.IsVisible);
            Assert.True(view.FindControl<ContentControl>("StatTilesUnderSongs")!.IsVisible);
            var cover = At(view.FindControl<Button>("LatestCover")!, win);
            var tilesTop = view.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Classes.Contains("library-stat") && b.IsEffectivelyVisible).Min(b => At(b, win).Top);
            _o.WriteLine($"{songs} rows: cover {cover.Top}..{cover.Bottom}, tiles ..{TilesBottom(view, win)}");
            Assert.Equal(At(rows[0], win).Top, cover.Top, 0.5);
            Assert.Equal(TilesBottom(view, win), cover.Bottom, 0.5);
            // No hole between the short list and its tiles: the same gap as under a full list.
            Assert.Equal(At(rows[^1], win).Bottom + 19, tilesTop, 0.5);
        }
        finally { win.Close(); }
    }

    /// <summary>One song: the cover is never smaller than the facts and Play beside it.</summary>
    [AvaloniaFact]
    public void OneSong_CoverHoldsTheText()
    {
        var (view, win) = Mount(1890, songs: 1);
        try
        {
            var cover = At(view.FindControl<Button>("LatestCover")!, win);
            var play = At(view.FindControl<Button>("LatestPlay")!, win);
            var info = At(view.FindControl<StackPanel>("LatestReleaseInfo")!, win);
            Assert.True(play.Top >= info.Bottom, $"Play {play.Top} overlaps the facts ending at {info.Bottom}");
            Assert.Equal(cover.Bottom, play.Bottom, 0.5);
        }
        finally { win.Close(); }
    }

    /// <summary>No latest release: its column and its gap go, About sits 24 px from Top Songs.</summary>
    [AvaloniaFact]
    public void NoLatestRelease_TheOtherTwoCloseUp()
    {
        var (view, win) = Mount(1890, songs: 5, latest: false);
        try
        {
            Assert.False(view.FindControl<Grid>("LatestReleaseBlock")!.IsEffectivelyVisible);
            Assert.True(view.FindControl<ContentControl>("StatTilesUnderSongs")!.IsVisible);
            var rows = Rows(view);
            var about = At(view.FindControl<Border>("AboutCard")!, win);
            Assert.Equal(At(rows[0], win).Right + ArtistDetailView.ColumnGap, about.Left, 0.5);
            Assert.Equal(At(rows[0], win).Top, about.Top, 0.5);
        }
        finally { win.Close(); }
    }

    /// <summary>A narrow page (the app's minimum window): Latest Release goes under Top Songs, so
    /// Top Songs is never squeezed.</summary>
    [AvaloniaTheory]
    [InlineData(860)]
    [InlineData(780)]
    public void Narrow_LatestReleaseGoesUnderTopSongs(int width)
    {
        var (view, win) = Mount(width, songs: 5);
        try
        {
            var row = view.FindControl<Grid>("OverviewTopRow")!;
            Assert.True(row.Classes.Contains("narrow"));
            var songs = At(view.FindControl<StackPanel>("TopSongsColumn")!, win);
            Assert.True(songs.Right - songs.Left >= ArtistDetailView.TopSongsMinWidth, $"Top Songs {songs.Right - songs.Left} wide");
            var cover = At(view.FindControl<Button>("LatestCover")!, win);
            var title = At(view.FindControl<TextBlock>("LatestReleaseTitle")!, win);
            Assert.True(title.Top > TilesBottom(view, win), "the release title is not under the tiles");
            Assert.Equal(songs.Left, cover.Left, 0.5);
            // The title over it starts on the same edge (MaxWidth centred it in the wide cell).
            Assert.Equal(At(view.FindControl<Grid>("TopSongsHeader")!.Children.OfType<TextBlock>().Single(), win).Left, title.Left, 0.5);
            Assert.Equal(ArtistDetailView.FullListCover, cover.Bottom - cover.Top, 0.5);
        }
        finally { win.Close(); }
    }

    [Fact]
    public void Breakpoints_LeaveTopSongsItsWidth()
    {
        Assert.Equal(264, ArtistDetailView.FullListCover);
        Assert.Equal(466, ArtistDetailView.LatestColumnWidth);
        Assert.Equal(64 + 340 + 466 + 24 + 340, ArtistDetailView.OverviewStackBelow);
        Assert.Equal(64 + 340 + 466, ArtistDetailView.OverviewNarrowBelow);
    }

    /// <summary>Lead 12-16: at 1600 px with three top songs the In library since tile read
    /// "December 2…". The whole month and year shows at every width and in every language.</summary>
    [AvaloniaTheory]
    [InlineData(1600, 3, "en")]
    [InlineData(1600, 2, "en")]
    [InlineData(1600, 5, "en")]
    [InlineData(1265, 3, "en")]
    [InlineData(1100, 3, "en")]
    [InlineData(860, 3, "en")]
    [InlineData(1600, 3, "de")]
    [InlineData(1600, 3, "ru")]
    [InlineData(1600, 3, "fr")]
    [InlineData(1265, 4, "ru")]
    public void InLibrarySince_ShowsTheWholeDate(int width, int songs, string culture)
    {
        Noctis.Localization.Loc.Instance.SetCulture(culture);
        try
        {
            ArtistOverviewShotsTests.EnsureAppStyles();
            var dir = Path.Combine(Path.GetTempPath(), "artist-layout-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            var (view, win, vm) = ArtistOverviewShotsTests.Mount(
                new ArtistOverviewShotsTests.Scene("t", WindowWidth: width, Songs: songs), dir);
            try
            {
                typeof(Noctis.ViewModels.ArtistDetailViewModel).GetProperty("InLibrarySinceDate")!
                    .SetValue(vm, new DateTime(2026, 12, 3));
                vm.InLibrarySince = "x";
                typeof(CommunityToolkit.Mvvm.ComponentModel.ObservableObject).GetMethod("OnPropertyChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, new[] { typeof(string) })!
                    .Invoke(vm, new object?[] { "InLibrarySinceDate" });
                ArtistOverviewShotsTests.Pump(100);
                win.UpdateLayout();

                var fit = view.GetVisualDescendants().OfType<Viewbox>().Single(v => v.Name == "InLibrarySinceFit" && v.IsEffectivelyVisible);
                var tile = fit.FindAncestorOfType<Border>()!;
                var text = (TextBlock)fit.Child!;
                Assert.Equal(Noctis.Models.LocalDateFormat.YearMonth(new DateTime(2026, 12, 3), Noctis.Localization.Loc.Instance.Culture), text.Text);
                Assert.DoesNotContain(text.TextLayout.TextLines, l => l.HasCollapsed);
                // Drawn inside the tile's padding, whole (layout rounding may give it a pixel of the padding).
                var drawn = new Rect(text.Bounds.Size).TransformToAABB(text.TransformToVisual(tile)!.Value);
                _o.WriteLine($"{width}/{songs}/{culture}: '{text.Text}' tile {tile.Bounds.Width:F0}, text {drawn.Left:F1}..{drawn.Right:F1} (natural {text.Bounds.Width:F1})");
                Assert.True(drawn.Left >= tile.Padding.Left - 1.5 && drawn.Right <= tile.Bounds.Width - tile.Padding.Right + 1.5,
                    $"text {drawn} in a tile {tile.Bounds.Width} wide");
                // Full size whenever it fits.
                var natural = text.Bounds.Width;
                if (natural <= tile.Bounds.Width - tile.Padding.Left - tile.Padding.Right)
                    Assert.Equal(natural, drawn.Width, 0.5);
            }
            finally { win.Close(); }
        }
        finally { Noctis.Localization.Loc.Instance.SetCulture("en"); }
    }
}
