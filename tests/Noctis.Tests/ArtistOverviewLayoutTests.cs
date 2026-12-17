using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17, design A: Latest Release beside Top Songs in columns of three (Apple Music's), and
/// About | Facts | In your library at the end; the Songs tab is a table with a sort, a filter and a toolbar that
/// stays at the top. These pin the edges and the widths at which the parts move.
/// </summary>
public class ArtistOverviewLayoutTests
{
    private readonly ITestOutputHelper _o;
    public ArtistOverviewLayoutTests(ITestOutputHelper o) => _o = o;

    private static Rect At(Visual v, Visual root) => new(v.TranslatePoint(default, root)!.Value, v.Bounds.Size);

    private static TextBlock TopSongsTitle(ArtistDetailView view) => view.FindControl<Grid>("TopSongsHeader")!
        .GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("section-title"));

    private static List<Button> Rows(ArtistDetailView view) => view.GetVisualDescendants().OfType<Button>()
        .Where(b => b.Classes.Contains("song-row") && b.IsEffectivelyVisible && b.FindAncestorOfType<ItemsControl>()?.Name == "PopularList").ToList();

    private static (ArtistDetailView View, Window Win, ArtistDetailViewModel Vm) Mount(int windowWidth, int songs, bool latest = true)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var dir = Path.Combine(Path.GetTempPath(), "artist-layout-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var (view, win, vm) = ArtistOverviewShotsTests.Mount(
            new ArtistOverviewShotsTests.Scene("t", WindowWidth: windowWidth, Songs: songs, Latest: latest), dir);
        win.UpdateLayout();
        return (view, win, vm);
    }

    [AvaloniaTheory]
    [InlineData(1890, 4)]
    [InlineData(1300, 2)]
    [InlineData(1010, 1)]
    public void FullList_FlowsDownTheColumns_AsTallAsTheCover(int width, int columns)
    {
        var (view, win, vm) = Mount(width, songs: 20);
        try
        {
            Assert.Equal(columns, vm.PopularColumns);
            var rows = Rows(view);
            Assert.Equal(3 * columns, rows.Count);
            var cover = At(view.FindControl<Button>("LatestCover")!, win);
            Assert.Equal(174, cover.Width, 0.5);
            Assert.Equal(174, cover.Height, 0.5);
            for (var c = 0; c < columns; c++)
            {
                var first = At(rows[3 * c], win);
                var last = At(rows[3 * c + 2], win);
                Assert.Equal(first.Left, last.Left, 0.5); // ranks 1-3 in one column
                Assert.Equal(cover.Top, first.Top, 1.5); // the row's own 1 px margin
                Assert.Equal(cover.Bottom, last.Bottom, 1.5);
                if (columns > 1) Assert.True(first.Width >= ArtistDetailView.SongColumnMinWidth, $"column {first.Width} wide");
            }
            // Both titles on one line.
            var topSongs = TopSongsTitle(view);
            Assert.Equal(At(topSongs, win).Center.Y, At(view.FindControl<TextBlock>("LatestReleaseTitle")!, win).Center.Y, 1.0);
            // The facts stand in the middle of the cover's height; Top Songs starts clear of them.
            var text = At(view.FindControl<StackPanel>("LatestReleaseText")!, win);
            Assert.Equal(cover.Center.Y, text.Center.Y, 1.0);
            Assert.Equal(text.Right + ArtistDetailView.ColumnGap, At(rows[0], win).Left, 0.5);
        }
        finally { win.Close(); }
    }

    /// <summary>Overview › Essential Albums: the most played, one edition of each; another edition
    /// only takes a place that would stay empty.</summary>
    [Fact]
    public void EssentialRow_MostPlayedFirst_OneEditionEach()
    {
        static Album A(string name, int plays) => new() { Id = Guid.NewGuid(), Name = name, Tracks = new List<Track> { new() { PlayCount = plays } } };
        var albums = new[] { A("New", 0), A("Demons (Deluxe Edition)", 9), A("Demons", 5), A("Legends", 7), A("Old", 0) }; // newest first
        string Names(int cap) => string.Join(", ", ArtistDetailViewModel.EssentialRow(albums, cap).Select(a => a.Name));
        Assert.Equal("Demons (Deluxe Edition), Legends, New", Names(3));
        Assert.Equal("Demons (Deluxe Edition), Legends, New, Old, Demons", Names(5));
    }

    /// <summary>The picture's colours behind the page keep the theme's text readable, whatever the picture.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PageBackdrop_IsNeverTooBrightOrTooDarkForTheText(bool dark)
    {
        var random = new Random(7);
        foreach (var spread in new[] { 0, 60, 256 })
        {
            var pixels = new byte[400];
            for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)(spread == 0 ? (dark ? 255 : 0) : random.Next(spread));
            Noctis.Helpers.ArtistPageBackdrop.Tone(pixels, dark);
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var at = Avalonia.Media.Color.FromRgb(pixels[i + 2], pixels[i + 1], pixels[i]);
                var text = dark ? Avalonia.Media.Colors.White : Avalonia.Media.Colors.Black;
                Assert.True(Noctis.Services.ThemeDerivation.ContrastRatio(text, at) >= 6.5, $"{at}");
                Assert.Equal(255, pixels[i + 3]);
            }
        }
    }

    /// <summary>A short list fills a column to three rows before the next starts, at the same width.</summary>
    [Theory]
    [InlineData(1, 3, 3, 1)]
    [InlineData(3, 3, 3, 3)]
    [InlineData(4, 3, 3, 3)]
    [InlineData(9, 3, 3, 3)]
    [InlineData(10, 3, 3, 4)]
    [InlineData(15, 3, 3, 5)]
    [InlineData(6, 3, 1, 2)]
    [InlineData(7, 1, 3, 7)]
    [InlineData(0, 3, 3, 0)]
    public void RowsPerColumn(int count, int columns, int minRows, int expected)
        => Assert.Equal(expected, Noctis.Controls.ColumnFlowPanel.RowsFor(count, columns, minRows));

    [AvaloniaFact]
    public void NoLatestRelease_TopSongsTakeTheWholeWidth()
    {
        var (view, win, _) = Mount(1890, songs: 20, latest: false);
        try
        {
            Assert.False(view.FindControl<Grid>("LatestReleaseBlock")!.IsEffectivelyVisible);
            Assert.Equal(At(view.FindControl<Grid>("OverviewTopRow")!, win).Left, At(Rows(view)[0], win).Left, 0.5);
        }
        finally { win.Close(); }
    }

    /// <summary>A narrow page (the app's minimum window): Latest Release goes under Top Songs.</summary>
    [AvaloniaTheory]
    [InlineData(860)]
    [InlineData(780)]
    public void Narrow_LatestReleaseGoesUnderTopSongs(int width)
    {
        var (view, win, _) = Mount(width, songs: 5);
        try
        {
            Assert.True(view.FindControl<Grid>("OverviewTopRow")!.Classes.Contains("narrow"));
            var songs = At(view.FindControl<StackPanel>("TopSongsColumn")!, win);
            var cover = At(view.FindControl<Button>("LatestCover")!, win);
            var title = At(view.FindControl<TextBlock>("LatestReleaseTitle")!, win);
            Assert.True(title.Top > songs.Bottom);
            Assert.Equal(songs.Left, cover.Left, 0.5);
            Assert.Equal(At(TopSongsTitle(view), win).Left, title.Left, 0.5);
        }
        finally { win.Close(); }
    }

    /// <summary>In your library beside About, under it on a narrow page; the whole month and year of
    /// "In library since" in every language (lead 12-16: "December 2…").</summary>
    [AvaloniaTheory]
    [InlineData(1890, false, "en")]
    [InlineData(1400, false, "ru")]
    [InlineData(1400, false, "de")]
    [InlineData(1100, true, "ru")]
    [InlineData(860, true, "fr")]
    public void LibraryFacts_BesideOrUnderAbout_ShowTheWholeDate(int width, bool stacked, string culture)
    {
        Noctis.Localization.Loc.Instance.SetCulture(culture);
        try
        {
            var (view, win, vm) = Mount(width, songs: 5);
            try
            {
                typeof(ArtistDetailViewModel).GetProperty("InLibrarySinceDate")!.SetValue(vm, new DateTime(2026, 12, 3));
                vm.InLibrarySince = "x";
                typeof(CommunityToolkit.Mvvm.ComponentModel.ObservableObject).GetMethod("OnPropertyChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, new[] { typeof(string) })!
                    .Invoke(vm, new object?[] { "InLibrarySinceDate" });
                ArtistOverviewShotsTests.Pump(100);
                win.UpdateLayout();
                var about = At(view.FindControl<Border>("AboutCard")!, win);
                var facts = At(view.FindControl<StackPanel>("LibraryFacts")!, win);
                Assert.Equal(stacked, facts.Top >= about.Bottom);
                if (!stacked) Assert.True(facts.Left > about.Right);
                Assert.Equal(At(view.FindControl<Grid>("AboutRow")!, win).Right, facts.Right, 1.5);
                var since = view.FindControl<TextBlock>("InLibrarySinceText")!;
                Assert.Equal(Noctis.Models.LocalDateFormat.YearMonth(new DateTime(2026, 12, 3), Noctis.Localization.Loc.Instance.Culture), since.Text);
                Assert.DoesNotContain(since.TextLayout.TextLines, l => l.HasCollapsed);
            }
            finally { win.Close(); }
        }
        finally { Noctis.Localization.Loc.Instance.SetCulture("en"); }
    }

    // ── Songs tab ──

    private static Track Song(string title, string album, Guid albumId, int number, int plays, int year, int added, int disc = 1) => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = "A", Album = album, AlbumId = albumId, TrackNumber = number, DiscNumber = disc,
        PlayCount = plays, Year = year, DateAdded = new DateTime(2026, 1, added, 0, 0, 0, DateTimeKind.Utc),
    };

    [Fact]
    public void SongOrders_AndTheAlbumLineOnTheFirstSongOfEach()
    {
        var (oldId, newId, lostId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var songs = new[]
        {
            Song("Delta", "Old", oldId, 2, 9, 2018, 5), Song("Alpha", "Old", oldId, 1, 1, 2018, 9),
            Song("Echo", "New", newId, 1, 5, 2023, 2, disc: 2), Song("Bravo", "New", newId, 7, 7, 2023, 1),
            Song("Zulu", "Lost", lostId, 0, 3, 2020, 7),
        };
        var albums = new[] { new Album { Id = newId, Name = "New" }, new Album { Id = oldId, Name = "Old" } };
        var ranked = ArtistDetailViewModel.RankPopular(songs, "", 0);
        string Order(string mode) => string.Join(" ", ArtistDetailViewModel.SortSongRows(ranked, mode, albums).Select(r => r.Track.Title));
        Assert.Equal("Delta Bravo Echo Zulu Alpha", Order("plays"));
        Assert.Equal("Bravo Echo Zulu Alpha Delta", Order("newest"));
        Assert.Equal("Alpha Zulu Delta Echo Bravo", Order("added"));
        Assert.Equal("Alpha Bravo Delta Echo Zulu", Order("title"));
        Assert.Equal("Bravo Echo Alpha Delta Zulu", Order("album"));

        var byAlbum = ArtistDetailViewModel.SortSongRows(ranked, "album", albums);
        Assert.Equal(new[] { "New", null, "Old", null, null }, byAlbum.Select(r => r.GroupAlbum?.Name));
        Assert.Equal(new[] { 7, 1, 1, 2, 1 }, byAlbum.Select(r => r.Rank)); // track numbers; a place where there is none
    }

    [AvaloniaFact]
    public void SongsTab_SortFilterAndPlay_FollowTheListOnScreen()
    {
        var (view, win, vm) = Mount(1400, songs: 12);
        try
        {
            vm.SelectTabCommand.Execute("songs");
            ArtistOverviewShotsTests.Pump(300);
            Assert.Equal(12, vm.AllSongs.Count);
            vm.SetSongSortCommand.Execute("title");
            ArtistOverviewShotsTests.Pump(200);
            var titles = vm.AllSongs.Select(r => r.Track.Title).ToList();
            Assert.Equal(titles.OrderBy(t => t, StringComparer.CurrentCultureIgnoreCase), titles);
            Assert.Equal(Enumerable.Range(1, 12), vm.AllSongs.Select(r => r.Rank));

            var wanted = titles[4];
            view.FindControl<TextBox>("SongFilterBox")!.Text = wanted;
            ArtistOverviewShotsTests.Pump(200);
            Assert.Contains(vm.AllSongs, r => r.Track.Title == wanted);
            Assert.True(vm.AllSongs.Count < 12);
            view.FindControl<TextBox>("SongFilterBox")!.Text = "";
            ArtistOverviewShotsTests.Pump(200);
            Assert.Equal(titles, vm.AllSongs.Select(r => r.Track.Title));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void SongsToolbar_StaysAtTheTop_WhileTheSongsScrollUnderIt()
    {
        var (view, win, vm) = Mount(1400, songs: 60);
        try
        {
            vm.SelectTabCommand.Execute("songs");
            ArtistOverviewShotsTests.Pump(400);
            var bar = view.FindControl<Border>("SongsToolbar")!;
            var sv = view.FindControl<ScrollViewer>("PageScrollViewer")!;
            var before = At(bar, sv);
            Assert.True(before.Top > 0);
            Assert.Null(bar.Background);
            foreach (var y in new[] { before.Top + 200, before.Top + 900 })
            {
                sv.Offset = new Vector(0, y);
                ArtistOverviewShotsTests.Pump(100);
                var at = bar.TransformToVisual(sv)!.Value.Transform(default);
                Assert.Equal(0, at.Y, 1.0);
                Assert.NotNull(bar.Background);
            }
            sv.Offset = default;
            ArtistOverviewShotsTests.Pump(100);
            Assert.Equal(before.Top, bar.TransformToVisual(sv)!.Value.Transform(default).Y, 1.0);
            Assert.Null(bar.Background);
        }
        finally { win.Close(); }
    }
}
