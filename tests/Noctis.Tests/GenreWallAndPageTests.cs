using System.Collections.Specialized;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The owner's two genre designs (12-16): A, the Genres page as a colour wall (a tile per genre in
/// its cover's colour, readable white text, Play / Shuffle on hover and focus, the list kept behind
/// the View menu, sort Name / Songs / Albums / Time, both saved), and C, a genre's own page built
/// like the artist page (header of covers, Overview | Albums | Artists | Songs), which every genre
/// link now opens instead of the Albums grid narrowed to the genre.
/// </summary>
public class GenreWallAndPageTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"noctis-genrewall-{Guid.NewGuid():N}");

    public GenreWallAndPageTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ── Library ──

    private static readonly SKColor[] Palette =
    [
        new(0xB0, 0x1E, 0x2F), new(0xE8, 0x7E, 0xB4), new(0x6B, 0x3F, 0xA0), new(0xD9, 0x3B, 0x2B),
        new(0x3E, 0x8E, 0xF0), new(0xE0, 0x7A, 0x2E), new(0xF2, 0xC2, 0x1B), new(0x1F, 0x8A, 0x8A),
        new(0x4F, 0x9A, 0x3A), new(0x8A, 0x5A, 0x3A), new(0xF4, 0xEE, 0xE0), new(0x14, 0x14, 0x14),
    ];

    private string Cover(int i) => ArtistOverviewShotsTests.Art(_dir, $"cover{i}", Palette[i % Palette.Length],
        Palette[(i * 5 + 3) % Palette.Length]);

    /// <summary><paramref name="genres"/> with <paramref name="albumsEach"/> albums of four songs each;
    /// a genre named with "nocover" has none.</summary>
    private FakeLibraryService Library(IReadOnlyList<string> genres, int albumsEach = 2, bool covers = true)
    {
        var lib = new FakeLibraryService();
        var n = 0;
        foreach (var genre in genres)
        {
            for (var a = 0; a < albumsEach; a++, n++)
            {
                var artist = $"Artist {n % 7}";
                var album = new Album
                {
                    Id = Guid.NewGuid(), Name = $"{genre} Album {a}", Artist = artist, Year = 2000 + n % 20,
                    ArtworkPath = covers && !genre.Contains("nocover") ? Cover(n) : null,
                };
                for (var t = 0; t < 4; t++)
                {
                    var track = new Track
                    {
                        Id = Guid.NewGuid(), Title = $"{genre} song {a}-{t}", Artist = artist, AlbumArtist = artist,
                        Album = album.Name, AlbumId = album.Id, Genre = genre, TrackNumber = t + 1,
                        Duration = TimeSpan.FromMinutes(3 + t), PlayCount = (n + t) % 5,
                        FilePath = Path.Combine(_dir, "m", $"{n}-{t}.flac"), AlbumArtworkPath = album.ArtworkPath,
                    };
                    album.Tracks.Add(track);
                    lib.TrackList.Add(track);
                }
                album.TrackCount = album.Tracks.Count;
                ((List<Album>)lib.Albums).Add(album);
            }
        }
        foreach (var artist in lib.TrackList.Select(t => t.Artist).Distinct())
            lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = artist, AlbumCount = 1, TrackCount = 4 });
        return lib;
    }

    private static PlayerViewModel Player(FakeLibraryService lib) =>
        new(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());

    private static void Pump(int n = 3)
    {
        for (var i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 8000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Pump(1);
            await Task.Delay(5);
        }
        Pump();
    }

    private static async Task PumpFor(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until) { Pump(1); await Task.Delay(5); }
    }

    private static GenreRow Row(string name, int albums, int songs, int minutes) =>
        new() { Name = name, AlbumCount = albums, SongCount = songs, TotalDuration = TimeSpan.FromMinutes(minutes) };

    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    // ── A: sort, layout and their settings ──

    [Fact]
    public void SortRows_EachMode_BothWays_UnknownAlwaysLast()
    {
        var rows = new List<GenreRow>
        {
            Row("Rock", 3, 40, 100), Row(GenreRow.UnknownKey, 9, 99, 999), Row("ambient", 1, 50, 300), Row("Jazz", 5, 10, 50),
        };
        string Names(string mode, bool asc) => string.Join(",", GenresViewModel.SortRows(rows, mode, asc).Select(r => r.Name));
        Assert.Equal("ambient,Jazz,Rock,Unknown", Names("name", true));
        Assert.Equal("Rock,Jazz,ambient,Unknown", Names("name", false));
        Assert.Equal("ambient,Rock,Jazz,Unknown", Names("songs", false));
        Assert.Equal("Jazz,Rock,ambient,Unknown", Names("songs", true));
        Assert.Equal("Jazz,Rock,ambient,Unknown", Names("albums", false));
        Assert.Equal("ambient,Rock,Jazz,Unknown", Names("time", false));
    }

    [AvaloniaFact]
    public async Task SetSort_PicksTheNaturalDirection_AndReordersTheShownRowsInPlace()
    {
        var lib = Library(["Pop", "Rock", "Ambient"]);
        lib.TrackList.Where(t => t.Genre == "Ambient").Take(1).ToList().ForEach(t => t.Genre = "Ambient");
        // Rock gets two more songs, so it leads the song count.
        var extra = ((List<Album>)lib.Albums).First(a => a.Name.StartsWith("Rock"));
        for (var i = 0; i < 2; i++)
        {
            var t = new Track { Id = Guid.NewGuid(), Title = $"x{i}", Artist = extra.Artist, Album = extra.Name, AlbumId = extra.Id, Genre = "Rock", FilePath = Path.Combine(_dir, $"x{i}.flac") };
            extra.Tracks.Add(t);
            lib.TrackList.Add(t);
        }
        using var vm = new GenresViewModel(lib, Player(lib));
        vm.IsActive = true;
        await PumpUntil(() => vm.Rows.Count == 3);
        Assert.Equal(["Ambient", "Pop", "Rock"], vm.Rows.Select(r => r.Name));
        var resets = 0;
        vm.Rows.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };

        vm.SetSortCommand.Execute("songs");
        Assert.Equal("songs", vm.SortMode);
        Assert.False(vm.SortAscending); // biggest first
        Assert.Equal("Rock", vm.Rows[0].Name);
        vm.SetSortCommand.Execute("Ascending");
        Assert.Equal("Rock", vm.Rows[^1].Name);
        vm.SetSortCommand.Execute("name");
        Assert.True(vm.SortAscending);
        Assert.Equal(["Ambient", "Pop", "Rock"], vm.Rows.Select(r => r.Name));
        Assert.Equal(0, resets); // moved in place, never rebuilt
        vm.SortMode = "bogus";
        Assert.Equal("name", vm.SortMode);

        // The list's column headers: a new column sorts by it, the same one flips it.
        vm.SortByColumnCommand.Execute("albums");
        Assert.Equal(("albums", false), (vm.SortMode, vm.SortAscending));
        vm.SortByColumnCommand.Execute("albums");
        Assert.Equal(("albums", true), (vm.SortMode, vm.SortAscending));
    }

    [AvaloniaFact]
    public void ViewMode_WallByDefault_TogglesToTheList_AndAnUnknownValueIsTheWall()
    {
        var lib = Library(["Pop"]);
        using var vm = new GenresViewModel(lib, Player(lib));
        Assert.False(vm.IsListView);
        vm.ToggleViewModeCommand.Execute(null);
        Assert.True(vm.IsListView);
        vm.ViewMode = "tiles";
        Assert.Equal("grid", vm.ViewMode);
    }

    [AvaloniaFact]
    public async Task Settings_GenreSortAndView_DefaultSaveReloadAndReset()
    {
        var root = Path.Combine(_dir, "settings");
        Directory.CreateDirectory(root);
        var settings = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistoryService());
        await settings.LoadAsync();
        Assert.Equal(("name", true, "grid"), (settings.GenreSortMode, settings.GenreSortAscending, settings.GenreViewMode));

        settings.GenreSortMode = "time";
        settings.GenreSortAscending = false;
        settings.GenreViewMode = "list";
        await settings.SaveAsync();
        var saved = await new PersistenceService(root).LoadSettingsAsync();
        Assert.Equal(("time", false, "list"), (saved.GenreSortMode, saved.GenreSortAscending, saved.GenreViewMode));

        var reloaded = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistoryService());
        await reloaded.LoadAsync();
        Assert.Equal(("time", false, "list"), (reloaded.GenreSortMode, reloaded.GenreSortAscending, reloaded.GenreViewMode));

        reloaded.ResetSettingsToDefaults(new AppSettings());
        Assert.Equal(("name", true, "grid"), (reloaded.GenreSortMode, reloaded.GenreSortAscending, reloaded.GenreViewMode));
    }

    [Theory]
    [InlineData(300, 1)]
    [InlineData(560, 2)]
    [InlineData(1310, 4)]
    [InlineData(2000, 7)]
    [InlineData(3800, 13)]
    public void ColumnsFor_TilesNeverNarrowerThanTheLeast_FromMinimumWidthTo4K(double width, int expected)
    {
        var columns = GenresViewModel.ColumnsFor(width);
        Assert.Equal(expected, columns);
        if (columns > 1) Assert.True(width / columns - GenresViewModel.TileGap >= GenresViewModel.MinTileWidth);
    }

    [AvaloniaFact]
    public async Task TileLines_CutTheRows_AndOnlyAChangedLineIsHandedOver()
    {
        var names = Enumerable.Range(0, 10).Select(i => $"Genre {i:00}").ToArray();
        var lib = Library(names, albumsEach: 1);
        using var vm = new GenresViewModel(lib, Player(lib));
        vm.UpdateGridColumns(4 * (GenresViewModel.MinTileWidth + GenresViewModel.TileGap) + 5);
        Assert.Equal(4, vm.GridColumns);
        vm.IsActive = true;
        await PumpUntil(() => vm.Rows.Count == 10);
        Assert.Equal([4, 4, 2], vm.TileRows.Select(l => l.Genres.Count));
        var before = vm.TileRows.ToList();

        // Genre 05 (second line) gains a song: its line alone is new.
        var album = ((List<Album>)lib.Albums).First(a => a.Name.StartsWith("Genre 05"));
        var t = new Track { Id = Guid.NewGuid(), Title = "new", Artist = album.Artist, Album = album.Name, AlbumId = album.Id, Genre = "Genre 05", FilePath = Path.Combine(_dir, "new.flac") };
        album.Tracks.Add(t);
        lib.TrackList.Add(t);
        lib.RaiseLibraryUpdated();
        await PumpUntil(() => vm.Rows.First(r => r.Name == "Genre 05").SongCount == 5);
        Assert.Same(before[0], vm.TileRows[0]);
        Assert.NotSame(before[1], vm.TileRows[1]);
        Assert.Same(before[2], vm.TileRows[2]);

        // Narrower: three a line.
        vm.UpdateGridColumns(3 * (GenresViewModel.MinTileWidth + GenresViewModel.TileGap) + 5);
        Assert.Equal([3, 3, 3, 1], vm.TileRows.Select(l => l.Genres.Count));
        Assert.Equal(vm.Rows, vm.TileRows.SelectMany(l => l.Genres));
    }

    // ── A: the tile's colour ──

    [Fact]
    public void TileFill_TheCountsLineReadsOnEveryCoverColour_AndATileShowsOnABlackPage()
    {
        var worst = double.MaxValue;
        for (var r = 0; r <= 255; r += 17)
        for (var g = 0; g <= 255; g += 17)
        for (var b = 0; b <= 255; b += 17)
        {
            var fill = GenreTileColors.TileFill(Color.FromRgb((byte)r, (byte)g, (byte)b));
            var contrast = GenreTileColors.CountsContrast(fill);
            worst = Math.Min(worst, contrast);
            Assert.True(contrast >= GenreTileColors.MinTextContrast, $"#{r:X2}{g:X2}{b:X2} → {fill}: {contrast:0.00}:1");
            // White at full strength (the name) reads even better; the tile stands off a black page.
            Assert.True(AlbumTintPalette.Contrast(Colors.White, fill) >= 4.5);
            Assert.True(AlbumTintPalette.Contrast(fill, Colors.Black) >= 1.6, $"#{r:X2}{g:X2}{b:X2} → {fill} melts into black");
        }
        _o.WriteLine($"worst counts contrast {worst:0.00}:1");
        foreach (var name in new[] { "Hip-Hop/Rap", "Pop", "موسيقى عربية", "J-ポップ", "Ambient", "x" })
        {
            Assert.True(GenreTileColors.CountsContrast(GenreTileColors.TileFill(GenreTileColors.NameColor(name, false))) >= 4.5);
            // The same name gives the same colour (FNV over the case-folded name, not string.GetHashCode).
            Assert.Equal(GenreTileColors.NameColor(name, false), GenreTileColors.NameColor(name.ToUpperInvariant(), false));
        }
    }

    [Fact]
    public void CoverColour_TakesTheVividHue_NotTheMuddyAverage_AndAGreyCoverStaysGrey()
    {
        const int w = 24;
        var pixels = new byte[w * w * 4];
        for (var i = 0; i < w * w; i++)
        {
            // Two thirds grey background, one third strong red.
            var red = i % 3 == 0;
            pixels[i * 4 + 0] = red ? (byte)0x30 : (byte)0x80; // B
            pixels[i * 4 + 1] = red ? (byte)0x20 : (byte)0x80; // G
            pixels[i * 4 + 2] = red ? (byte)0xD0 : (byte)0x80; // R
            pixels[i * 4 + 3] = 255;
        }
        var c = GenreTileColors.FromPixels(pixels, w, w, w * 4);
        Assert.True(c.R > c.G + 80 && c.R > c.B + 60, $"expected red, got {c}");

        for (var i = 0; i < w * w; i++) { pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = 0x90; }
        var grey = GenreTileColors.FromPixels(pixels, w, w, w * 4);
        Assert.True(Math.Abs(grey.R - grey.G) < 6 && Math.Abs(grey.G - grey.B) < 6, $"expected grey, got {grey}");
    }

    [Fact]
    public void CoverColour_ReadsAFileOnce_AndAgainOnlyWhenItChanges()
    {
        var path = Cover(3);
        var first = GenreTileColors.CoverColor(path);
        Assert.NotNull(first);
        Assert.True(GenreTileColors.TryGetCached(path, out var cached));
        Assert.Equal(first, cached);
        // A replaced cover (a newer file time) is read again.
        ArtistOverviewShotsTests.Art(_dir, "other", new SKColor(0x10, 0x60, 0xF0), new SKColor(0x10, 0x60, 0xF0));
        File.Copy(Path.Combine(_dir, "other.png"), path, overwrite: true);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        var second = GenreTileColors.CoverColor(path);
        Assert.NotEqual(first, second);
        Assert.Null(GenreTileColors.CoverColor(Path.Combine(_dir, "missing.jpg")));
    }

    // ── A: the wall in a window ──

    private sealed record Wall(GenresViewModel Vm, GenresView View, Window Window, FakeLibraryService Lib) : IDisposable
    {
        public ListBox List => View.FindControl<ListBox>("GenreWall")!;
        public List<Button> Tiles => List.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("genre-tile") && b.IsEffectivelyVisible).ToList();
        public void Dispose() { Window.Close(); Vm.Dispose(); Pump(); }
    }

    private async Task<Wall> MountWall(IReadOnlyList<string> genres, double width = 1400, double height = 900, ThemeVariant? theme = null,
        FlowDirection flow = FlowDirection.LeftToRight, int albumsEach = 2)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = Library(genres, albumsEach);
        var vm = new GenresViewModel(lib, Player(lib));
        var view = new GenresView { DataContext = vm, FlowDirection = flow };
        var window = new Window { Width = width, Height = height, Content = view, RequestedThemeVariant = theme ?? ThemeVariant.Dark };
        window.Show();
        vm.IsActive = true;
        await PumpUntil(() => vm.Rows.Count == genres.Count);
        await PumpUntil(() => vm.Rows.All(r => r.HasTileColor));
        Pump();
        return new Wall(vm, view, window, lib);
    }

    private static readonly string[] Twelve =
        ["Hip-Hop/Rap", "Pop", "R&B/Soul", "Alternative", "K-Pop", "Dance", "Latin", "Electronic", "Soundtrack", "Country", "Holiday", "House"];

    [AvaloniaFact]
    public async Task Wall_TilesWearTheirCoversColours_AndAClickOrEnterOpensTheGenre()
    {
        using var w = await MountWall(Twelve);
        Assert.False(w.Vm.IsListView);
        Assert.False(w.View.FindControl<ListBox>("GenreList")!.IsEffectivelyVisible);
        var tiles = w.Tiles;
        Assert.Equal(12, tiles.Count);
        // Every tile's body wears its genre's own brush, read from its cover off the UI thread.
        foreach (var tile in tiles)
        {
            var row = Assert.IsType<GenreRow>(tile.DataContext);
            Assert.NotNull(row.CoverColor);
            var body = tile.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("genre-tile-body"));
            Assert.Same(row.TileBrush, body.Background);
        }
        Assert.True(tiles.Select(t => ((GenreRow)t.DataContext!).TileColor).Distinct().Count() >= 6, "the wall is a wall of colours");

        string? opened = null;
        w.Vm.GenreOpened += (_, g) => opened = g;
        tiles[2].Command!.Execute(tiles[2].CommandParameter);
        Assert.Equal(((GenreRow)tiles[2].DataContext!).Name, opened);

        // Keyboard: the tile takes focus (Tab) and Enter opens it.
        opened = null;
        Assert.True(tiles[5].Focus(NavigationMethod.Tab));
        tiles[5].RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = tiles[5] });
        Pump();
        Assert.Equal(((GenreRow)tiles[5].DataContext!).Name, opened);
    }

    [AvaloniaFact]
    public async Task Wall_PlayAndShuffle_ShowUnderThePointerAndOnKeyboardFocus_AndPlayTheGenre()
    {
        using var w = await MountWall(Twelve);
        var tile = w.Tiles[1];
        var actions = tile.GetVisualDescendants().OfType<LazyCell>().Single(p => p.Classes.Contains("genre-tile-actions"));
        Assert.False(actions.IsVisible);
        Assert.Null(actions.Child); // not built before it is wanted
        var centre = tile.TranslatePoint(new Point(tile.Bounds.Width / 2, 30), w.Window)!.Value;
        w.Window.MouseMove(centre);
        await PumpFor(400);
        Assert.True(actions.IsVisible);
        Assert.NotNull(actions.Child);
        Assert.Equal(1, actions.Opacity, 2);
        w.Window.MouseMove(new Point(2, w.Window.Bounds.Height - 2));
        await PumpFor(400);
        Assert.False(actions.IsVisible);

        // Keyboard focus on the tile shows them too, and Tab goes on to its Play button.
        Assert.True(tile.Focus(NavigationMethod.Tab));
        await PumpFor(400);
        Assert.True(actions.IsVisible);
        var play = actions.GetVisualDescendants().OfType<Button>().First();
        // Both the covers' dark disc with a white glyph in its centre (owner 12-17).
        foreach (var button in actions.GetVisualDescendants().OfType<Button>())
        {
            Assert.Equal(Color.Parse("#B3232325"), ((ISolidColorBrush)button.Background!).Color);
            var glyph = button.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single();
            Assert.Equal(Colors.White, ((ISolidColorBrush)glyph.Fill!).Color);
            var ink = glyph.RenderedGeometry!.Bounds.Center;
            var at = glyph.TranslatePoint(ink, button)!.Value;
            Assert.Equal(18, at.X, 1.0);
            Assert.Equal(18, at.Y, 0.6);
        }
        play.Focus(NavigationMethod.Tab);
        await PumpFor(400);
        Assert.True(actions.IsVisible);
        Assert.Equal(1, actions.Opacity, 2);
        Assert.Same(w.Vm.PlayGenreCommand, play.Command);
        Assert.Same(tile.DataContext, play.CommandParameter);
    }

    [AvaloniaTheory]
    [InlineData(800, false)]
    [InlineData(1400, false)]
    [InlineData(3840, false)]
    [InlineData(1400, true)]
    public async Task Wall_LongNamesOtherScriptsAndRtl_StayInsideTheirTiles_AtEveryWidth(double width, bool rtl)
    {
        string[] genres =
        [
            "Progressive Psychedelic Post-Rock Instrumental Experimental Ambient",
            "موسيقى عربية كلاسيكية", "日本のポップス", "Hip-Hop/Rap", "A", "nocover Lo-Fi", GenreRow.UnknownKey,
        ];
        using var w = await MountWall(genres, width, 900, flow: rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight, albumsEach: 1);
        var tiles = w.Tiles;
        Assert.Equal(genres.Length, tiles.Count);
        var columns = w.Vm.GridColumns;
        foreach (var tile in tiles)
        {
            if (columns > 1) Assert.True(tile.Bounds.Width >= GenresViewModel.MinTileWidth - 1, $"tile {tile.Bounds.Width:0} at {width}");
            var name = tile.GetVisualDescendants().OfType<HighlightTextBlock>().Single();
            var box = In(name, tile);
            Assert.True(box.X >= -0.5 && box.Right <= tile.Bounds.Width + 0.5, $"name runs out of its tile ({box} in {tile.Bounds.Width:0})");
            // Two lines at most: the body's 2 px border, the 15 px top margin, two 26 px lines.
            Assert.True(box.Bottom <= 2 + 15 + 2 * 26 + 1, $"the name keeps to two lines ({box})");
            foreach (var line in tile.GetVisualDescendants().OfType<TextBlock>().Where(t => t is not HighlightTextBlock && t.IsEffectivelyVisible).ToList())
            {
                var r = In(line, tile);
                Assert.True(r.Bottom <= tile.Bounds.Height && r.X >= -0.5 && r.Right <= tile.Bounds.Width + 0.5, $"counts fit the tile ({r})");
            }
        }
        // The one without any cover: its name's colour, a tag glyph in the cover's place.
        var bare = tiles.Single(t => ((GenreRow)t.DataContext!).Name.Contains("nocover"));
        Assert.False(((GenreRow)bare.DataContext!).HasArtwork);
        Assert.Contains(bare.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>(), p => p.IsEffectivelyVisible);
    }

    /// <summary><paramref name="v"/>'s box in <paramref name="ancestor"/>'s coordinates (mirrored
    /// layouts included: a right-to-left element's origin is its right edge).</summary>
    private static Rect In(Visual v, Visual ancestor) => new Rect(v.Bounds.Size).TransformToAABB(v.TransformToVisual(ancestor)!.Value);

    [AvaloniaFact]
    public async Task Wall_AnUnchangedLibraryUpdate_LeavesTheLinesTilesAndScrollAlone()
    {
        var names = Enumerable.Range(0, 120).Select(i => $"Genre {i:000}").ToArray();
        using var w = await MountWall(names, albumsEach: 1);
        var sv = w.List.FindDescendantOfType<ScrollViewer>()!;
        sv.Offset = new Vector(0, 900);
        Pump();
        var lines = w.Vm.TileRows.ToList();
        var tiles = w.Tiles;
        var events = 0;
        w.Vm.TileRows.CollectionChanged += (_, _) => events++;
        for (var i = 0; i < 3; i++)
        {
            w.Lib.RaiseLibraryUpdated();
            await PumpFor(300);
        }
        Assert.Equal(0, events);
        Assert.Equal(lines, w.Vm.TileRows.ToList());
        Assert.Equal(900, sv.Offset.Y);
        Assert.Equal(tiles, w.Tiles);
    }

    [AvaloniaFact]
    public async Task Wall_SearchNarrowsTheTiles_HighlightsTheMatch_AndShowsTheEmptyState()
    {
        using var w = await MountWall(Twelve);
        w.Vm.ApplyFilter("pop");
        Pump();
        Assert.Equal(["K-Pop", "Pop"], w.Tiles.Select(t => ((GenreRow)t.DataContext!).Name).OrderBy(n => n));
        Assert.All(w.Tiles.Select(t => t.GetVisualDescendants().OfType<HighlightTextBlock>().Single()), h => Assert.Equal("pop", h.HighlightText));
        w.Vm.ApplyFilter("zzz");
        Pump();
        Assert.True(w.Vm.IsEmpty);
        Assert.Empty(w.Tiles);
    }

    // ── C: the genre's page ──

    [Fact]
    public void Gather_AlbumsByPlays_ArtistsByPlays_TopSongsFallBackWhenNothingWasPlayed()
    {
        var lib = Library(["Rock", "Pop"], albumsEach: 3);
        var snap = GenreDetailViewModel.Gather(lib.Albums, lib.Artists, "rock");
        Assert.Equal(3, snap.Albums.Count);
        Assert.Equal(12, snap.SongCount);
        Assert.True(snap.Albums.Zip(snap.Albums.Skip(1)).All(p => p.First.Tracks.Sum(t => t.PlayCount) >= p.Second.Tracks.Sum(t => t.PlayCount)));
        Assert.Equal(snap.Ranked.Select(r => r.Track.PlayCount).OrderByDescending(x => x), snap.Ranked.Select(r => r.Track.PlayCount));
        Assert.Equal(Enumerable.Range(1, 12), snap.Ranked.Select(r => r.Rank));
        Assert.All(snap.Artists, a => Assert.Contains(lib.Artists, x => ReferenceEquals(x, a)));

        // Nothing played: favourites, then rating, then the newest added lead.
        foreach (var t in lib.TrackList) { t.PlayCount = 0; t.DateAdded = new DateTime(2020, 1, 1); }
        var fav = lib.TrackList.First(t => t.Genre == "Rock" && t.Title.EndsWith("2-3"));
        fav.IsFavorite = true;
        var rated = lib.TrackList.First(t => t.Genre == "Rock" && t.Title.EndsWith("0-1"));
        rated.Rating = 5;
        var newest = lib.TrackList.First(t => t.Genre == "Rock" && t.Title.EndsWith("1-0"));
        newest.DateAdded = new DateTime(2026, 1, 1);
        var ranked = GenreDetailViewModel.Gather(lib.Albums, lib.Artists, "Rock").Ranked.Select(r => r.Track).ToList();
        Assert.Equal([fav, rated, newest], ranked.Take(3));
    }

    [Fact]
    public void HeaderWall_FillsEverySlot_EvenForAOneAlbumGenre()
    {
        Assert.Empty(GenreDetailViewModel.BuildWall([], 10, 3));
        var one = GenreDetailViewModel.BuildWall(["a.jpg"], 10, 3);
        Assert.Equal(30, one.Count);
        Assert.All(one, c => Assert.Equal("a.jpg", c));
        var few = GenreDetailViewModel.BuildWall(["a", "b", "c", "d", "e"], 6, 3);
        // Lines start on different covers, so the same cover does not stack in a column.
        Assert.NotEqual(few[0], few[6]);
    }

    [AvaloniaFact]
    public async Task GenrePage_StatsTabs_AndAnUnchangedUpdateLeavesEveryListAlone()
    {
        var lib = Library(["Hip-Hop/Rap", "Pop"], albumsEach: 4);
        using var vm = new GenreDetailViewModel("Hip-Hop/Rap", lib, Player(lib));
        await PumpUntil(() => vm.IsLoaded);
        Assert.Equal("4 albums · 16 songs · 1h 12m", vm.StatsLine);
        Assert.Equal("Hip-Hop/Rap", vm.DisplayName); // "/" stays one genre
        Assert.Equal(GenreDetailViewModel.TopSongRows * vm.TopSongColumns, vm.TopSongs.Count);
        Assert.True(vm.HasHeaderCovers);
        Assert.True(vm.IsTabOverview);
        Assert.Empty(vm.AllSongs); // filled when the tab opens
        vm.SelectTabCommand.Execute("songs");
        Assert.Equal(16, vm.AllSongs.Count);
        vm.SelectTabCommand.Execute("bogus");
        Assert.True(vm.IsTabOverview);
        vm.SelectTabCommand.Execute("albums");

        var top = vm.TopSongs;
        var overview = vm.OverviewAlbums;
        var lines = vm.AlbumLines.ToList();
        var changes = 0;
        vm.AllSongs.CollectionChanged += (_, _) => changes++;
        vm.AlbumLines.CollectionChanged += (_, _) => changes++;
        vm.ArtistLines.CollectionChanged += (_, _) => changes++;
        for (var i = 0; i < 3; i++)
        {
            lib.RaiseLibraryUpdated();
            await PumpFor(150);
        }
        Assert.Equal(0, changes);
        Assert.Same(top, vm.TopSongs);
        Assert.Same(overview, vm.OverviewAlbums);
        Assert.Equal(lines, vm.AlbumLines.ToList());
        Assert.True(vm.IsTabAlbums);

        // A play reorders Top Songs; the albums stay where they are, and only the rows whose
        // rank changed are handed over (the song moved from 16th to 1st: the 16 rows above it).
        var rowsBefore = vm.AllSongs.ToList();
        var replaced = 0;
        vm.AllSongs.CollectionChanged += (_, e) => replaced += e.Action == NotifyCollectionChangedAction.Reset ? 1000 : e.NewItems?.Count ?? 0;
        var second = vm.AllSongs[1].Track;
        second.PlayCount = 1000;
        lib.RaiseLibraryUpdated();
        await PumpUntil(() => ReferenceEquals(vm.TopSongs[0].Track, second));
        Assert.Same(second, vm.AllSongs[0].Track);
        Assert.Equal(2, replaced); // ranks 1 and 2 swapped; ranks 3-16 kept their row objects
        Assert.Equal(rowsBefore.Skip(2), vm.AllSongs.Skip(2));
    }

    /// <summary>Live 12-16: Top Artists stayed blank until the Artists page had been open; no one
    /// asked for the pictures. The page asks for those it shows, once, and shows them as they land.</summary>
    [AvaloniaFact]
    public async Task GenrePage_AsksForItsArtistsPictures_AndShowsThemWhenTheyLand()
    {
        var lib = Library(["Rock"], albumsEach: 3);
        var asked = new List<Artist>();
        Action<Artist, string>? ready = null;
        var arrived = new TaskCompletionSource();
        using var vm = new GenreDetailViewModel("Rock", lib, Player(lib), fetchPictures: (artists, onReady, _) =>
        {
            asked.AddRange(artists);
            ready = onReady;
            return arrived.Task;
        });
        await PumpUntil(() => vm.IsLoaded && asked.Count > 0);
        Assert.Equal(vm.TopArtists, asked);
        var before = vm.TopArtists;
        asked[0].ImagePath = "new.jpg";
        ready!(asked[0], "new.jpg");
        await PumpUntil(() => !ReferenceEquals(before, vm.TopArtists));
        Assert.Equal(before, vm.TopArtists); // the same artists, their tiles made again
        Assert.Contains(vm.ArtistLines, l => l.Artists.Contains(asked[0]));

        // The Artists tab asks for the rest only; an unchanged library asks for nothing more.
        vm.SelectTabCommand.Execute("artists");
        lib.RaiseLibraryUpdated();
        await PumpFor(200);
        Assert.Equal(asked.Distinct().Count(), asked.Count);
        arrived.SetResult();
    }

    [AvaloniaFact]
    public void Tile_CountsFollowALanguageSwitch()
    {
        var row = new GenreRow { Name = "Rock", AlbumCount = 2, SongCount = 5 };
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        row.RefreshLanguage();
        Assert.Contains(nameof(GenreRow.CountsText), raised);
        Assert.Contains(nameof(GenreRow.DisplayName), raised);
    }

    [AvaloniaFact]
    public async Task GenrePage_PlayShuffleAndASongPlayTheGenre_FromTheGenresSource()
    {
        var lib = Library(["Rock", "Pop"], albumsEach: 2);
        var player = Player(lib);
        using var vm = new GenreDetailViewModel("rock", lib, player);
        await PumpUntil(() => vm.IsLoaded);
        vm.PlayAllCommand.Execute(null);
        Assert.Equal(8, player.UpNext.Count + 1);
        Assert.All(player.UpNext.Append(player.CurrentTrack!), t => Assert.Equal("Rock", t.Genre));
        var song = vm.TopSongs[2].Track;
        vm.PlaySongCommand.Execute(song);
        Assert.Same(song, player.CurrentTrack);
    }

    // ── Navigation: every genre link opens the page; Back returns to tab and place ──

    private static ArtistAboutSheetTests.Boot Boot(int width = 1400)
    {
        var b = ArtistAboutSheetTests.Start(width);
        b.Window.DataTemplates.Insert(0, new FuncDataTemplate<GenreDetailViewModel>((_, _) => new GenreDetailView(), supportsRecycling: false));
        b.Window.DataTemplates.Insert(0, new FuncDataTemplate<GenresViewModel>((_, _) => new GenresView(), supportsRecycling: false));
        return b;
    }

    private static void Navigate(MainWindowViewModel vm, string key) =>
        typeof(MainWindowViewModel).GetMethod("Navigate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [key]);

    [AvaloniaFact]
    public void OpenGenre_OpensTheGenrePage_UnderGenres_AndBackReturnsToTheSameTabAndPlace()
    {
        using var b = Boot();
        Navigate(b.Vm, "genres");
        ArtistAboutSheetTests.PumpUntil(() => b.Vm.CurrentView is GenresViewModel);
        Assert.True(b.Vm.TopBar.HasGenreSort);

        b.Vm.OpenGenre("Pop");
        var page = Assert.IsType<GenreDetailViewModel>(b.Vm.CurrentView);
        Assert.False(b.Vm.TopBar.HasGenreSort);
        var genresInSidebar = b.Vm.Sidebar.NavItems.Any(n => n.Key == "genres");
        if (genresInSidebar) Assert.Equal("genres", b.Vm.Sidebar.SelectedNavItem?.Key);
        ArtistAboutSheetTests.PumpUntil(() => page.IsLoaded && b.Window.GetVisualDescendants().OfType<GenreDetailView>().Any(v => v.IsEffectivelyVisible));
        Assert.Equal(12, page.SongCount);

        page.SelectTabCommand.Execute("songs");
        var view = b.Window.GetVisualDescendants().OfType<GenreDetailView>().First(v => v.IsEffectivelyVisible);
        var sv = view.FindControl<ScrollViewer>("PageScrollViewer")!;
        ArtistAboutSheetTests.Pump();
        sv.Offset = new Vector(0, Math.Min(250, sv.Extent.Height - sv.Viewport.Height));
        ArtistAboutSheetTests.Pump();
        var y = sv.Offset.Y;

        // On to an album from the page, then Back: the same page, tab and place.
        page.OpenAlbumCommand.Execute(page.OverviewAlbums[0]);
        Assert.IsType<AlbumDetailViewModel>(b.Vm.CurrentView);
        b.Vm.GoBackInHistoryCommand.Execute(null);
        Assert.Same(page, b.Vm.CurrentView);
        Assert.True(page.IsTabSongs);
        ArtistAboutSheetTests.PumpUntil(() => b.Window.GetVisualDescendants().OfType<GenreDetailView>().Any(v => v.IsEffectivelyVisible
            && Math.Abs(v.FindControl<ScrollViewer>("PageScrollViewer")!.Offset.Y - y) < 1));
        var back = b.Window.GetVisualDescendants().OfType<GenreDetailView>().First(v => v.IsEffectivelyVisible);
        Assert.Equal(y, back.FindControl<ScrollViewer>("PageScrollViewer")!.Offset.Y, 0);
        if (genresInSidebar) Assert.Equal("genres", b.Vm.Sidebar.SelectedNavItem?.Key);

        // And Back again lands on the Genres page with its sort and View icons.
        b.Vm.GoBackInHistoryCommand.Execute(null);
        Assert.IsType<GenresViewModel>(b.Vm.CurrentView);
        Assert.True(b.Vm.TopBar.HasGenreSort);
    }

    [AvaloniaFact]
    public void GenreLinks_OnTheArtistAlbumAndPlaySource_AllLeadToTheGenrePage()
    {
        using var b = Boot();
        var artist = ArtistAboutSheetTests.OpenArtist(b);
        artist.OpenGenreCommand.Execute("Pop");
        Assert.Equal("Pop", Assert.IsType<GenreDetailViewModel>(b.Vm.CurrentView).Genre);

        var album = b.Vm.GetType().GetField("_library", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(b.Vm) is ILibraryService lib
            ? lib.Albums[0] : throw new InvalidOperationException();
        b.Vm.OpenAlbumDetail(album);
        var detail = Assert.IsType<AlbumDetailViewModel>(b.Vm.CurrentView);
        detail.OpenGenreCommand.Execute("Pop");
        Assert.IsType<GenreDetailViewModel>(b.Vm.CurrentView);
        // The Albums page is no longer narrowed to a genre by any of them.
        var albums = (LibraryAlbumsViewModel)b.Vm.GetType().GetField("_albumsVm", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(b.Vm)!;
        Assert.False(albums.IsGenreFiltered);
    }

    // ── C: the page in a window (virtualized tabs) ──

    [AvaloniaFact]
    public async Task GenrePage_BigGenre_RealizesOnlyTheLinesAndRowsOnScreen()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = Library(["Rock"], albumsEach: 300, covers: false);
        var player = Player(lib);
        using var vm = new GenreDetailViewModel("Rock", lib, player);
        var view = new GenreDetailView { DataContext = vm };
        var window = new Window { Width = 1500, Height = 1000, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
        window.Show();
        try
        {
            await PumpUntil(() => vm.IsLoaded);
            Pump();
            vm.SelectTabCommand.Execute("albums");
            await PumpFor(200);
            var lines = vm.AlbumLines.Count;
            var realizedLines = view.FindControl<ItemsControl>("AlbumLinesList")!.GetVisualDescendants().OfType<TileRow>().Count();
            _o.WriteLine($"album lines {lines}, realized {realizedLines}, columns {vm.GridColumns}");
            Assert.True(lines >= 30);
            Assert.InRange(realizedLines, 1, 12);

            vm.SelectTabCommand.Execute("songs");
            await PumpFor(200);
            Assert.Equal(1200, vm.AllSongs.Count);
            var rows = view.FindControl<ItemsControl>("SongsList")!.GetVisualDescendants().OfType<Button>().Count(x => x.Classes.Contains("song-row"));
            Assert.InRange(rows, 1, 40);
        }
        finally { window.Close(); Pump(); }
    }

    // ── Pictures (opt-in): NOCTIS_TEST_SKIA=1, NOCTIS_GENRE_SHOTS=folder ──

    [AvaloniaFact]
    public async Task Shots_WallAndPage_DarkAndLight()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_GENRE_SHOTS");
        Assert.SkipUnless(HeadlessTestApp.RealRendering && !string.IsNullOrEmpty(dir), "set NOCTIS_TEST_SKIA=1 and NOCTIS_GENRE_SHOTS");
        Directory.CreateDirectory(dir!);
        foreach (var light in new[] { false, true })
        {
            var theme = light ? ThemeVariant.Light : ThemeVariant.Dark;
            var tag = light ? "light" : "dark";
            using (var w = await MountWall(Twelve, 1394, 900, theme))
            {
                await PumpUntil(() => w.Window.GetVisualDescendants().OfType<CachedImage>().Where(i => i.IsEffectivelyVisible).All(i => i.Source != null), 5000);
                ArtistOverviewShotsTests.Pump(300);
                w.Window.CaptureRenderedFrame()!.Save(Path.Combine(dir!, $"A-wall-{tag}.png"));
                var tile = w.Tiles[0];
                w.Window.MouseMove(tile.TranslatePoint(new Point(60, 40), w.Window)!.Value);
                ArtistOverviewShotsTests.Pump(400);
                w.Window.CaptureRenderedFrame()!.Save(Path.Combine(dir!, $"A-wall-hover-{tag}.png"));
            }
            using (var w = await MountWall(
                       ["Progressive Psychedelic Post-Rock Instrumental Experimental", "موسيقى عربية كلاسيكية", "日本のポップス", "nocover Lo-Fi", GenreRow.UnknownKey, "A"],
                       820, 700, theme, albumsEach: 1))
            {
                ArtistOverviewShotsTests.Pump(300);
                w.Window.CaptureRenderedFrame()!.Save(Path.Combine(dir!, $"A-wall-edge-{tag}.png"));
            }

            var lib = Library(Twelve, albumsEach: 6);
            using var vm = new GenreDetailViewModel("Hip-Hop/Rap", lib, Player(lib));
            var view = new GenreDetailView { DataContext = vm };
            var window = new Window { Width = 1394, Height = 1000, Content = view, RequestedThemeVariant = theme };
            window.Show();
            try
            {
                await PumpUntil(() => vm.IsLoaded);
                ArtistOverviewShotsTests.Pump(300);
                await PumpUntil(() => window.GetVisualDescendants().OfType<CachedImage>().Where(i => i.IsEffectivelyVisible).All(i => i.Source != null), 5000);
                ArtistOverviewShotsTests.Pump(300);
                window.CaptureRenderedFrame()!.Save(Path.Combine(dir!, $"C-page-{tag}.png"));
                vm.SelectTabCommand.Execute("albums");
                ArtistOverviewShotsTests.Pump(500);
                window.CaptureRenderedFrame()!.Save(Path.Combine(dir!, $"C-albums-{tag}.png"));
                vm.SelectTabCommand.Execute("songs");
                ArtistOverviewShotsTests.Pump(500);
                window.CaptureRenderedFrame()!.Save(Path.Combine(dir!, $"C-songs-{tag}.png"));
            }
            finally { window.Close(); Pump(); }
        }
    }

    // ── Bench (opt-in): the wall's glide against the Artists grid's ──

    [AvaloniaFact]
    public async Task Bench_GenreWall_AgainstTheArtistsGrid()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NOCTIS_GENRES_BENCH") == "1", "set NOCTIS_GENRES_BENCH=1");
        var count = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_GENRES_BENCH_ROWS"), out var r) && r > 0 ? r : 300;
        var lines = new List<string>();
        for (var round = 0; round < 3; round++)
        {
            using (var w = await MountWall(Enumerable.Range(0, count).Select(i => $"Genre {i:000} {(char)('A' + i % 26)}wave").ToArray(), 2048, 1094, albumsEach: 1))
                lines.Add($"round {round} " + GenresScrollCostTests.Glide("genre-wall", w.List, count));

            ArtistOverviewShotsTests.EnsureAppStyles();
            var lib = new FakeLibraryService();
            for (var i = 0; i < count; i++)
            {
                var name = $"Artist {i:000} {(char)('A' + i % 26)}wave";
                lib.TrackList.Add(new Track { Id = Guid.NewGuid(), Title = $"S{i}", Artist = name, AlbumArtist = name, Album = $"A{i}", FilePath = Path.Combine(_dir, "a", $"{i}.flac"), Duration = TimeSpan.FromMinutes(3) });
                lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = name, TrackCount = 1, AlbumCount = 1, ImagePath = Cover(i) });
            }
            var avm = new LibraryArtistsViewModel(lib);
            var view = new LibraryArtistsView { DataContext = avm };
            var window = new Window { Width = 2048, Height = 1094, Content = view };
            window.Show();
            avm.Refresh();
            await PumpUntil(() => avm.ArtistRows.Sum(x => x.Artists.Count) == count);
            try { lines.Add($"round {round} " + GenresScrollCostTests.Glide("artists-grid", view.FindControl<ListBox>("ArtistListBox")!, count)); }
            finally { window.Close(); Pump(); }
        }
        foreach (var line in lines) _o.WriteLine(line);
        var outPath = Environment.GetEnvironmentVariable("NOCTIS_GENRES_BENCH_OUT");
        if (!string.IsNullOrEmpty(outPath)) File.AppendAllLines(outPath, lines);
    }
}
