using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-18 genre sweep: a genre page's sections agree with each other and with the library's own
/// lists (the Artists page groups songs by <see cref="Track.GroupingArtist"/>).
/// </summary>
public class GenrePageSections1218Tests
{
    private static Track Song(Album album, string title, string artist, string genre, int plays = 0)
    {
        var track = new Track
        {
            Id = Guid.NewGuid(), Title = title, Artist = artist, AlbumArtist = album.Artist, Album = album.Name,
            AlbumId = album.Id, Genre = genre, TrackNumber = album.Tracks.Count + 1, Duration = TimeSpan.FromMinutes(3),
            PlayCount = plays, FilePath = $"C:/m/{album.Name}/{title}.flac",
        };
        album.Tracks.Add(track);
        return track;
    }

    private static Album NewAlbum(string name, string albumArtist) =>
        new() { Id = Guid.NewGuid(), Name = name, Artist = albumArtist, Year = 2020 };

    /// <summary>The library's artists as LibraryService builds them: one per song's grouping artist.</summary>
    private static FakeLibraryService Library(params Album[] albums)
    {
        var lib = new FakeLibraryService();
        foreach (var album in albums)
        {
            album.TrackCount = album.Tracks.Count;
            ((List<Album>)lib.Albums).Add(album);
            lib.TrackList.AddRange(album.Tracks);
        }
        foreach (var name in lib.TrackList.Select(t => t.GroupingArtist).Distinct(StringComparer.OrdinalIgnoreCase))
            lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = name });
        return lib;
    }

    /// <summary>A compilation ("Various Artists") and a duo's album: their singers' songs are in
    /// the genre's Songs tab, and the singers are artists in the library, so the Artists tab and
    /// Top Artists list them. The album artist "Various Artists" (no songs of its own) is no
    /// library artist and was the only name looked up, so the page listed none of them.</summary>
    [Fact]
    public void Gather_ListsTheArtistsOfTheGenresSongs_OnCompilationsAndDuoAlbumsToo()
    {
        var hits = NewAlbum("Pop Hits 2020", "Various Artists");
        Song(hits, "Hello", "Adele", "Pop", plays: 9);
        Song(hits, "Chandelier", "Sia", "Pop", plays: 4);
        Song(hits, "Lose Yourself", "Eminem", "Hip-Hop/Rap", plays: 50);
        var duo = NewAlbum("Shallow Days", "Lady Gaga & Bradley Cooper");
        Song(duo, "Shallow", "Lady Gaga feat. Bradley Cooper", "Pop", plays: 2);
        var lib = Library(hits, duo);

        var snap = GenreDetailViewModel.Gather(lib.Albums, lib.Artists, "Pop");

        Assert.Equal(3, snap.SongCount);
        Assert.Equal(["Adele", "Sia", "Lady Gaga"], snap.Artists.Select(a => a.Name));
        Assert.All(snap.Artists, a => Assert.Contains(lib.Artists, x => ReferenceEquals(x, a)));
        // Eminem's song on the compilation is not Pop: he is not one of its artists.
        Assert.DoesNotContain(snap.Artists, a => a.Name == "Eminem");
    }

    /// <summary>"Rock" on most songs, "rock" on one: the Genres page shows one genre, spelled as
    /// the library first has it. A Genre link on the "rock" song (Songs list, album or lyrics
    /// page) passes the song's own spelling, and the page it opened was titled "rock", a page
    /// that looked like another genre than the tile's.</summary>
    [AvaloniaFact]
    public async Task GenrePage_FromAnotherSpellingsLink_IsTitledAsTheGenresPageShowsIt()
    {
        var first = NewAlbum("Loud", "Band");
        Song(first, "One", "Band", "Rock");
        Song(first, "Two", "Band", "Rock");
        var second = NewAlbum("Quiet", "Singer");
        Song(second, "Three", "Singer", "Pop; rock");
        var lib = Library(first, second);

        var row = Assert.Single(GenresViewModel.BuildRows(lib.Albums), r => r.SongCount == 3);
        Assert.Equal("Rock", row.Name);

        using var fromLink = new GenreDetailViewModel("rock", lib, Player(lib));
        await PumpUntil(() => fromLink.IsLoaded);
        Assert.Equal(3, fromLink.SongCount);
        Assert.Equal(row.Name, fromLink.DisplayName);
        Assert.Equal(row.Name, fromLink.Genre);

        // An update keeps the title (no flip back to the link's spelling and over again).
        var titles = new List<string?>();
        fromLink.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(GenreDetailViewModel.DisplayName)) titles.Add(fromLink.DisplayName); };
        lib.RaiseLibraryUpdated();
        await Task.Delay(150);
        Pump();
        Assert.Empty(titles);
        Assert.Equal("Rock", fromLink.DisplayName);
    }

    /// <summary>A sort click on the colour wall of 400 genres: the rows move in place (one
    /// event a moved row), and the wall's lines were re-cut after every one of those events, so
    /// each line was handed over again hundreds of times (32,320 line replacements, the shown
    /// tiles re-made each time) for one click. The wall is now re-cut once, after the move.</summary>
    [AvaloniaFact]
    public async Task Wall_ASortClick_HandsEachLineOverOnce_NotOnceAMovedGenre()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var albums = Enumerable.Range(0, 400).Select(i =>
        {
            var a = NewAlbum($"Album {i}", $"Artist {i}");
            for (var k = 0; k <= i % 5; k++) Song(a, $"s{k}", $"Artist {i}", $"Genre {i:000}");
            return a;
        }).ToArray();
        var lib = Library(albums);
        using var vm = new GenresViewModel(lib, Player(lib));
        var view = new Noctis.Views.GenresView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        try
        {
            vm.IsActive = true;
            await PumpUntil(() => vm.Rows.Count == 400);
            Pump();
            var lines = vm.TileRows.Count;
            var lineEvents = 0;
            vm.TileRows.CollectionChanged += (_, _) => lineEvents++;

            foreach (var sort in new[] { "Descending", "songs", "Ascending", "name" })
            {
                lineEvents = 0;
                vm.SetSortCommand.Execute(sort);
                Pump();
                Assert.True(lineEvents <= lines, $"{sort}: {lineEvents} line changes for {lines} lines");
                // The wall shows the rows in their order.
                Assert.Equal(vm.Rows, vm.TileRows.SelectMany(l => l.Genres));
            }
            Assert.Equal("Genre 000", vm.Rows[0].Name);
        }
        finally { window.Close(); }
    }

    /// <summary>The app's genre page template recycles its view (App.axaml DataTemplate, the
    /// PageDeck re-uses the shown view for the next page of the same template): a genre opened
    /// while another genre's page is shown (the player's "go to the playing source") gets the
    /// same GenreDetailView with a new DataContext.</summary>
    [AvaloniaFact]
    public async Task GenrePage_OpenedOverAScrolledGenrePage_StartsAtTheTop_AndBackLandsWhereTheFirstWas()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var albums = Enumerable.Range(0, 120).Select(i =>
        {
            var a = NewAlbum($"Album {i}", $"Artist {i % 9}");
            for (var k = 0; k < 3; k++) Song(a, $"s{k}", $"Artist {i % 9}", i % 2 == 0 ? "Rock" : "Pop");
            return a;
        }).ToArray();
        var lib = Library(albums);
        var player = Player(lib);
        using var rock = new GenreDetailViewModel("Rock", lib, player);
        using var pop = new GenreDetailViewModel("Pop", lib, player);
        var deck = new Noctis.Controls.PageDeck();
        deck.DataTemplates.Add(new Avalonia.Controls.Templates.FuncDataTemplate<GenreDetailViewModel>((_, _) => new Noctis.Views.GenreDetailView(), supportsRecycling: true));
        var window = new Window { Width = 1500, Height = 1000, Content = deck };
        window.Show();
        try
        {
            deck.Page = rock;
            await PumpUntil(() => rock.IsLoaded && pop.IsLoaded);
            rock.SelectTabCommand.Execute("albums");
            Pump();
            var view = Assert.IsType<Noctis.Views.GenreDetailView>(deck.ShownView);
            var sv = view.FindControl<ScrollViewer>("PageScrollViewer")!;
            sv.Offset = new Vector(0, 1500);
            Pump();
            var y = sv.Offset.Y;
            Assert.True(y > 1000, $"the page did not scroll ({y})");

            deck.Page = pop;
            await Task.Delay(50);
            Pump();
            Assert.Same(view, deck.ShownView); // re-used, as in the app
            Assert.Equal(0, sv.Offset.Y);

            // Back to Rock (the same view again): Rock's own place.
            deck.Page = rock;
            await PumpUntil(() => Math.Abs(sv.Offset.Y - y) < 1, budgetMs: 2000);
            Assert.Equal(y, sv.Offset.Y, 0);
        }
        finally { window.Close(); Pump(); }
    }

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

    private static PlayerViewModel Player(FakeLibraryService lib) =>
        new(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());

    /// <summary>An album's cover is one file per album ({albumId}.jpg): a new cover overwrites
    /// it. The genre's tile kept the old cover's colour (the colour cache was read without the
    /// file's time, and the row, same path and counts, was kept) until the app restarted.</summary>
    [AvaloniaFact]
    public async Task Wall_ANewCoverAtTheSamePath_RecoloursTheTile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"noctis-genrecover-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var red = new SkiaSharp.SKColor(0xD0, 0x20, 0x20);
            var blue = new SkiaSharp.SKColor(0x20, 0x40, 0xE0);
            var path = ArtistOverviewShotsTests.Art(dir, "cover", red, red);
            var album = NewAlbum("Red Album", "Band");
            album.ArtworkPath = path;
            Song(album, "One", "Band", "Rock");
            var lib = Library(album);
            using var vm = new GenresViewModel(lib, Player(lib)) { IsActive = true };
            await PumpUntil(() => vm.Rows.Count == 1 && vm.Rows[0].CoverColor != null);
            var before = vm.Rows[0].CoverColor!.Value;
            Assert.True(before.R > before.B, $"red cover read as {before}");

            // The same file, a new picture (a newer write time), and the library says so.
            ArtistOverviewShotsTests.Art(dir, "blue", blue, blue);
            File.Copy(Path.Combine(dir, "blue.png"), path, overwrite: true);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            lib.RaiseLibraryUpdated();
            await PumpUntil(() => vm.Rows[0].CoverColor is { } c && c.B > c.R, budgetMs: 3000);

            var after = vm.Rows[0].CoverColor!.Value;
            Assert.True(after.B > after.R, $"the tile kept the old cover's colour {after}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
