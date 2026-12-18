using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17: the artist page's Songs tab "lagging real bad" (228 songs and Top Favorites). Cause
/// found: the list's panel was Avalonia's VirtualizingStackPanel, which takes a row that scrolls
/// out of the tree and builds and styles the next one from the template (~7 ms a row headless, a
/// new row for every one scrolled in); the app's RetainingVirtualizingStackPanel keeps the rows
/// and re-binds them. And pages of 50, kept in the view model.
/// </summary>
public class ArtistSongsTabLag1217eTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    public ArtistSongsTabLag1217eTests(ITestOutputHelper o)
    {
        _o = o;
        ArtworkCache.DisposeGrace = TimeSpan.Zero;
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = (_, w) => new WriteableBitmap(new PixelSize(w, w), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
    }

    public void Dispose()
    {
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = null;
        ArtworkCache.DisposeGrace = TimeSpan.FromSeconds(2);
    }

    internal static List<Album> Artist(string artist, int songs)
    {
        var albums = new List<Album>();
        var n = 0;
        for (var a = 0; n < songs; a++)
        {
            var id = Guid.NewGuid();
            var album = new Album { Id = id, Name = $"Album {a:000}", Artist = artist, Year = 2000 + a % 25, Tracks = new List<Track>(),
                ArtworkPath = Path.Combine("C:\\", "art", id + ".jpg") };
            for (var i = 1; i <= 12 && n < songs; i++, n++)
                album.Tracks.Add(new Track
                {
                    Id = Guid.NewGuid(), Title = $"Song {n:0000}", Artist = artist, AlbumArtist = artist, Album = album.Name,
                    AlbumId = id, TrackNumber = i, DiscNumber = 1, Year = album.Year, Duration = TimeSpan.FromMinutes(3),
                    PlayCount = songs - n, IsFavorite = n % 37 == 0, AlbumArtworkPath = album.ArtworkPath,
                    FilePath = Path.Combine("C:\\", "m", id + "-" + i + ".flac"),
                });
            album.TrackCount = album.Tracks.Count;
            albums.Add(album);
        }
        return albums;
    }

    private static void Frame(Window win)
    {
        Dispatcher.UIThread.RunJobs();
        Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        win.UpdateLayout();
    }

    /// <summary>Prints what opening and scrolling the tab costs (timings are not asserted: CI
    /// noise); asserts that scrolling re-binds the rows it has instead of building new ones.</summary>
    [AvaloniaTheory]
    [InlineData(228)]
    [InlineData(2000)]
    public void Scrolling_ReusesTheRows_Probe(int count)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var albums = Artist("Probe Artist", count);
        ((List<Album>)lib.Albums).AddRange(albums);
        lib.TrackList.AddRange(albums.SelectMany(a => a.Tracks));
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("Probe Artist", lib, player);
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window { Width = 1600, Height = 1000, Content = view };
        win.Show();
        Frame(win);
        var list = view.FindControl<ItemsControl>("AllSongsList")!;
        int prepared = 0, cleared = 0;
        list.ContainerPrepared += (_, _) => prepared++;
        list.ContainerClearing += (_, _) => cleared++;
        var sw = Stopwatch.StartNew();
        vm.SelectTabCommand.Execute("songs");
        Frame(win);
        _o.WriteLine($"{count}: switch first frame {sw.Elapsed.TotalMilliseconds:F0} ms, prepared {prepared}");
        for (var i = 0; i < 30; i++) Frame(win);
        // Warm: away and back.
        vm.SelectTabCommand.Execute("overview");
        for (var i = 0; i < 10; i++) Frame(win);
        sw.Restart();
        vm.SelectTabCommand.Execute("songs");
        var tSel = sw.Elapsed.TotalMilliseconds;
        Frame(win);
        _o.WriteLine($"{count}: switch again: command {tSel:F0} ms, first frame {sw.Elapsed.TotalMilliseconds:F0} ms");
        for (var i = 0; i < 30; i++) Frame(win);
        _o.WriteLine($"{count}: switch all slices {sw.Elapsed.TotalMilliseconds:F0} ms, rows {vm.AllSongs.Count}, prepared {prepared}");
        var scroll = view.FindControl<ScrollViewer>("PageScrollViewer")!;
        var top = scroll.Offset.Y;
        var times = new List<double>();
        prepared = 0; cleared = 0;
        var rowsMeasured = 0;
        var y = top;
        var steps = 0;
        var extents = new List<double>();
        var rowButtons = new HashSet<Button>();
        double tJobs = 0, tTick = 0, tLayout = 0, tSet = 0;
        while (y < scroll.Extent.Height - scroll.Viewport.Height && steps < 200)
        {
            y += 120;
            sw.Restart();
            scroll.Offset = new Vector(0, y);
            var a = sw.Elapsed.TotalMilliseconds;
            Dispatcher.UIThread.RunJobs();
            var b = sw.Elapsed.TotalMilliseconds;
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            var c = sw.Elapsed.TotalMilliseconds;
            win.UpdateLayout();
            var d = sw.Elapsed.TotalMilliseconds;
            tSet += a; tJobs += b - a; tTick += c - b; tLayout += d - c;
            times.Add(d);
            extents.Add(scroll.Extent.Height);
            foreach (var btn in list.GetVisualDescendants().OfType<Button>().Where(x => x.Classes.Contains("song-row"))) rowButtons.Add(btn);
            steps++;
        }
        _o.WriteLine($"{count}: split set {tSet:F0} jobs {tJobs:F0} tick {tTick:F0} layout {tLayout:F0} ms; distinct row buttons {rowButtons.Count}");
        times.Sort();
        // The page's 50 rows scrolled through: about a screenful of rows built, then re-bound.
        Assert.Equal(ArtistDetailViewModel.SongsPageSize, vm.AllSongs.Count);
        Assert.InRange(rowButtons.Count, 1, 30);
        Assert.Equal(0, cleared);
        _o.WriteLine($"{count}: scroll {steps} steps of 120 px: median {times[times.Count / 2]:F1} ms, p90 {times[(int)(times.Count * 0.9)]:F1}, max {times[^1]:F1}; prepared {prepared}, cleared {cleared}; extent {extents.Min():F0}..{extents.Max():F0}; realized now {list.GetRealizedContainers().Count()}");
        win.Close();
    }
    // ── Pages of 50 ──

    private static (ArtistDetailViewModel Vm, FakeLibraryService Lib, PlayerViewModel Player) Page(int songs)
    {
        var lib = new FakeLibraryService();
        var albums = Artist("Probe Artist", songs);
        ((List<Album>)lib.Albums).AddRange(albums);
        lib.TrackList.AddRange(albums.SelectMany(a => a.Tracks));
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("Probe Artist", lib, player);
        vm.SelectTabCommand.Execute("songs");
        Dispatcher.UIThread.RunJobs();
        return (vm, lib, player);
    }

    [AvaloniaFact]
    public void Pages_Of50_NumbersCarryOn_TheLastPageHoldsTheRest()
    {
        var (vm, _, _) = Page(228);
        Assert.Equal(50, ArtistDetailViewModel.SongsPageSize);
        Assert.Equal(50, vm.AllSongs.Count);
        Assert.Equal(228, vm.SongsTotal);
        Assert.Equal(5, vm.SongsPageCount);
        Assert.True(vm.HasSongsPages);
        Assert.Equal("1–50 of 228", vm.SongsPageText);
        Assert.False(vm.PreviousSongsPageCommand.CanExecute(null));
        Assert.True(vm.NextSongsPageCommand.CanExecute(null));
        Assert.Equal(Enumerable.Range(1, 50), vm.AllSongs.Select(r => r.Rank));

        var changed = 0;
        vm.SongsPageChanged += (_, _) => changed++;
        vm.NextSongsPageCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, changed);
        Assert.Equal("51–100 of 228", vm.SongsPageText);
        Assert.Equal(Enumerable.Range(51, 50), vm.AllSongs.Select(r => r.Rank));
        Assert.True(vm.PreviousSongsPageCommand.CanExecute(null));

        for (var i = 0; i < 5; i++) vm.NextSongsPageCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(4, vm.SongsPage);
        Assert.Equal(28, vm.AllSongs.Count);
        Assert.Equal("201–228 of 228", vm.SongsPageText);
        Assert.False(vm.NextSongsPageCommand.CanExecute(null));
        vm.PreviousSongsPageCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(151, vm.AllSongs[0].Rank);
    }

    [AvaloniaFact]
    public void FiftyOrFewer_NoPager()
    {
        var (vm, _, _) = Page(50);
        Assert.False(vm.HasSongsPages);
        Assert.Equal(50, vm.AllSongs.Count);
        Assert.False(vm.NextSongsPageCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public void SortFilterAndSearch_ApplyToTheWholeList_AndStartAtPageOne()
    {
        var (vm, _, _) = Page(228);
        vm.NextSongsPageCommand.Execute(null);
        vm.NextSongsPageCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, vm.SongsPage);

        vm.SetSongSortCommand.Execute("title");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, vm.SongsPage);
        // Sorted as a whole: the first page starts with the first title of all 228.
        Assert.Equal("Song 0000", vm.AllSongs[0].Track.Title);
        Assert.Equal(228, vm.SongsTotal);

        vm.NextSongsPageCommand.Execute(null);
        vm.SongFilter = "Song 01";   // Song 0100–0199: 100 songs
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, vm.SongsPage);
        Assert.Equal(100, vm.SongsTotal);
        Assert.Equal("1–50 of 100", vm.SongsPageText);

        vm.NextSongsPageCommand.Execute(null);
        vm.ApplyFilter("Song 02");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, vm.SongsPage);
    }

    [AvaloniaFact]
    public void PlayingARowOnPageTwo_QueuesTheWholeSortedFilteredList_FromThatSong()
    {
        var (vm, _, player) = Page(228);
        vm.SetSongSortCommand.Execute("title");
        vm.NextSongsPageCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        var row = vm.AllSongs[3];                 // #54 of 228
        Assert.Equal(54, row.Rank);
        vm.PlayRowCommand.Execute(row);
        Assert.Same(row.Track, player.CurrentTrack);
        // Up next: every later song of the whole list, past this page's end.
        Assert.Equal(228 - 54, player.UpNext.Count);
        Assert.Equal("Song 0227", player.UpNext[^1].Title);
    }

    [AvaloniaFact]
    public void ALibraryChange_KeepsThePage_ThePlayingSongsPageIsNotForcedOpen()
    {
        var (vm, lib, player) = Page(228);
        vm.NextSongsPageCommand.Execute(null);
        vm.NextSongsPageCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        vm.PlayRowCommand.Execute(vm.AllSongs[0]);     // a song on page 3 plays
        vm.PreviousSongsPageCommand.Execute(null);
        vm.PreviousSongsPageCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        var changed = 0;
        vm.SongsPageChanged += (_, _) => changed++;
        lib.RaiseLibraryUpdated();                     // a play-count save
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, vm.SongsPage);
        Assert.Equal(0, changed);
        Assert.Equal(1, vm.AllSongs[0].Rank);
    }

    [AvaloniaFact]
    public void ThePager_ShowsOnlyWithPages_AndANewPageBringsTheListsTopIntoView()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var (vm, _, _) = Page(228);
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        try
        {
            for (var i = 0; i < 6; i++) Frame(win);
            var pager = view.FindControl<StackPanel>("SongsPager")!;
            Assert.True(pager.IsEffectivelyVisible);
            Assert.Equal("1–50 of 228", view.FindControl<TextBlock>("SongsPageRange")!.Text);
            var next = view.FindControl<Button>("SongsPageNext")!;
            var previous = view.FindControl<Button>("SongsPagePrevious")!;
            Assert.False(previous.IsEffectivelyEnabled);
            Assert.False(string.IsNullOrEmpty(Avalonia.Automation.AutomationProperties.GetName(next)));

            // Down at the pager, Next: the list's top comes back into view, the new page's first row
            // right under the toolbar.
            var scroll = view.FindControl<ScrollViewer>("PageScrollViewer")!;
            scroll.Offset = new Vector(0, scroll.Extent.Height);
            for (var i = 0; i < 4; i++) Frame(win);
            next.Command!.Execute(null);
            for (var i = 0; i < 6; i++) Frame(win);
            var toolbar = view.FindControl<Border>("SongsToolbar")!;
            var list = view.FindControl<ItemsControl>("AllSongsList")!;
            var listTop = list.TranslatePoint(new Point(0, 0), scroll)!.Value.Y;
            Assert.InRange(listTop, 0, scroll.Viewport.Height / 2);
            Assert.Contains(list.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("song-row") && b.IsEffectivelyVisible && ((TopSongRow)b.DataContext!).Rank == 51);
            Assert.True(previous.IsEffectivelyEnabled);
            Assert.NotNull(toolbar);
        }
        finally { win.Close(); }
    }
}
