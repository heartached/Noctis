using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>Artists page bug hunt (12-18): the name sort's order and the list view's keyboard place.</summary>
public class ArtistsPage1218dTests
{
    private static Artist A(string name, int tracks = 1, int albums = 1, bool favorite = false) => new()
    {
        Id = LibraryService.ComputeArtistId(name), Name = name, TrackCount = tracks, AlbumCount = albums, IsFavorite = favorite,
    };

    private static Track Song(string artist, int seconds) => new()
    {
        Id = Guid.NewGuid(),
        Title = $"{artist} {seconds}",
        Artist = artist,
        AlbumArtist = artist,
        Album = "Album",
        AlbumId = Track.ComputeAlbumId(artist, "Album"),
        Duration = TimeSpan.FromSeconds(seconds),
    };

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    // ── Name sort ──

    /// <summary>"Édith Piaf" and "Ólafur Arnalds" sorted after "Zedd": the ordinal compare put
    /// every accented first letter past Z. The Songs and Genres pages sort names by the culture.</summary>
    [Fact]
    public void NameSort_PutsAnAccentedNameUnderItsLetter_NotAfterZ()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var artists = new List<Artist> { A("Zedd"), A("Ólafur Arnalds"), A("Eminem"), A("Édith Piaf"), A("Adele"), A("Oasis") };
            var names = LibraryArtistsViewModel.BuildRows(artists, string.Empty, "name", ascending: true)
                .SelectMany(r => r.Artists).Select(a => a.Name).ToList();
            Assert.Equal(new[] { "Adele", "Édith Piaf", "Eminem", "Oasis", "Ólafur Arnalds", "Zedd" }, names);

            var down = LibraryArtistsViewModel.BuildRows(artists, string.Empty, "name", ascending: false)
                .SelectMany(r => r.Artists).Select(a => a.Name).ToList();
            Assert.Equal(new[] { "Zedd", "Ólafur Arnalds", "Oasis", "Eminem", "Édith Piaf", "Adele" }, down);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    /// <summary>What the culture compare costs the rebuild's worker over 4,000 artists. A report.</summary>
    [Fact]
    public void NameSort_OverFourThousandArtists_Report()
    {
        var artists = Enumerable.Range(0, 4000).Select(i => A($"{(char)('A' + i % 26)}rtist {i * 7919 % 4000}")).ToList();
        LibraryArtistsViewModel.BuildRows(artists, string.Empty, "name", ascending: true); // JIT, counts lines
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var rows = LibraryArtistsViewModel.BuildRows(artists, string.Empty, "name", ascending: true);
        TestContext.Current.TestOutputHelper?.WriteLine($"PROBE name sort: {artists.Count} artists, {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(4000, rows.Sum(r => r.Artists.Count));
    }

    // ── Every selected artist's songs (Ctrl+A, then Add to Playlist / Play Next) ──

    /// <summary>The owner's library size: 7,200 songs on 900 albums by 1,500 artists, all selected.</summary>
    private static (FakeLibraryService lib, List<Artist> artists) OwnerSizedLibrary()
    {
        var lib = new FakeLibraryService();
        var albums = new List<Album>();
        var artists = new List<Artist>();
        for (var i = 0; i < 1500; i++) artists.Add(A($"Artist {i:D4}"));
        for (var a = 0; a < 900; a++)
        {
            var albumArtist = $"Artist {a % 1500:D4}";
            var album = new Album { Id = Track.ComputeAlbumId(albumArtist, $"Album {a}"), Name = $"Album {a}", Artist = albumArtist };
            for (var n = 0; n < 8; n++)
            {
                var i = a * 8 + n;
                var credit = n == 7 ? $"{albumArtist} feat. Artist {(a + 700) % 1500:D4}" : albumArtist;
                var t = new Track
                {
                    Id = Guid.NewGuid(), Title = $"Song {i}", Artist = credit, AlbumArtist = albumArtist, Album = album.Name,
                    AlbumId = album.Id, TrackNumber = n + 1, Duration = TimeSpan.FromMinutes(3),
                };
                album.Tracks.Add(t);
                lib.TrackList.Add(t);
            }
            albums.Add(album);
        }
        lib.Albums = albums;
        lib.ArtistList.AddRange(artists);
        return (lib, artists);
    }

    [AvaloniaFact]
    public void TracksOfEveryArtist_OverAnOwnerSizedLibrary_Report()
    {
        var (lib, artists) = OwnerSizedLibrary();
        var vm = new LibraryArtistsViewModel(lib);
        vm.TracksOfArtists(artists.Take(20)); // JIT
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var tracks = vm.TracksOfArtists(artists);
        TestContext.Current.TestOutputHelper?.WriteLine($"PROBE all artists' songs: {artists.Count} artists, {tracks.Count} songs, {sw.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Equal(lib.TrackList.Count, tracks.Count);
    }

    // ── List view: the keyboard place survives a rebuild ──

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static void Settle(Window window, int passes = 6)
    {
        for (var i = 0; i < passes; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static List<ListBoxItem> Realized(ListBox list) =>
        list.GetRealizedContainers().OfType<ListBoxItem>().ToList();

    private static Point CentreOf(Visual v, Window window)
        => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), window)!.Value;

    private static async Task<(LibraryArtistsViewModel vm, LibraryArtistsView view, Window window)> MountListAsync(int artists)
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        for (var i = 0; i < artists; i++)
        {
            var name = $"Artist {i:D4}";
            lib.ArtistList.Add(A(name, 1, 1));
            lib.TrackList.Add(Song(name, 180));
        }
        var vm = new LibraryArtistsViewModel(lib) { ViewMode = "list" };
        vm.IsActive = true;
        await PumpUntil(() => vm.ListRows.Count == artists);
        var view = new LibraryArtistsView { DataContext = vm };
        var window = new Window { Width = 1300, Height = 800, Content = view };
        window.Show();
        Settle(window);
        return (vm, view, window);
    }

    /// <summary>
    /// A rebuild (a portrait landing every 2 s during a sweep, a song's play counted, a library
    /// update) replaced every list row, and the ListBox dropped its selected item with them: the
    /// arrow keys then started over from the first row and Enter did nothing.
    /// </summary>
    [AvaloniaFact]
    public async Task ListView_ARebuild_KeepsTheKeyboardPlace_ForTheArrowsAndEnter()
    {
        var (vm, view, window) = await MountListAsync(60);
        try
        {
            Artist? opened = null;
            vm.ArtistOpened += (_, a) => opened = a;

            var row = Realized(view.ArtistTable)[5];
            var clicked = ((ArtistListRow)row.DataContext!).Artist.Name;
            var p = CentreOf(row, window);
            window.MouseDown(p, MouseButton.Left);
            window.MouseUp(p, MouseButton.Left);
            Settle(window, 2);
            Assert.Equal(5, view.ArtistTable.SelectedIndex);

            // The rebuild the portrait sweep's timer runs (same search, same sort).
            var before = vm.ListRows[0];
            vm.ApplyFilter(string.Empty);
            await PumpUntil(() => !ReferenceEquals(vm.ListRows[0], before));
            Settle(window, 3);
            Assert.NotSame(before, vm.ListRows[0]);

            Assert.Equal(5, view.ArtistTable.SelectedIndex);
            window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            Assert.Equal(6, view.ArtistTable.SelectedIndex);
            Assert.Equal("Artist 0006", ((ArtistListRow)view.ArtistTable.SelectedItem!).Name);
            Assert.NotEqual(clicked, ((ArtistListRow)view.ArtistTable.SelectedItem!).Name);
            Assert.Equal(new[] { "Artist 0006" }, vm.SelectedArtists.Select(a => a.Name));

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("Artist 0006", opened?.Name);
        }
        finally { window.Close(); }
    }

    /// <summary>Escape cleared the keyboard place on purpose: a rebuild must not bring it back.</summary>
    [AvaloniaFact]
    public async Task ListView_ARebuild_AfterEscape_LeavesNoRowSelected()
    {
        var (vm, view, window) = await MountListAsync(30);
        try
        {
            var row = Realized(view.ArtistTable)[3];
            var p = CentreOf(row, window);
            window.MouseDown(p, MouseButton.Left);
            window.MouseUp(p, MouseButton.Left);
            Settle(window, 2);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Settle(window, 2);
            Assert.Equal(-1, view.ArtistTable.SelectedIndex);

            var before = vm.ListRows[0];
            vm.ApplyFilter(string.Empty);
            await PumpUntil(() => !ReferenceEquals(vm.ListRows[0], before));
            Settle(window, 3);
            Assert.Equal(-1, view.ArtistTable.SelectedIndex);
            Assert.Empty(vm.SelectedArtists);
        }
        finally { window.Close(); }
    }
}
