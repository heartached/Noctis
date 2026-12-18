using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #318 "make it possible to add artist(s) to custom playlist": Add to Playlist in the
/// artist menus (grid tile, list row, the artist page), multi-select on the Artists page in both
/// layouts with the selection bar. The Favorites page part: FavoriteArtistsOnFavoritesTests.
/// </summary>
public class ArtistsToPlaylistTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "a318-" + Guid.NewGuid().ToString("N"));

    public ArtistsToPlaylistTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private FavoriteArtistsService NewFavorites() => new(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json"));

    // ── Library ──

    internal static Album MakeAlbum(string name, string artist, params (string title, string trackArtist)[] tracks)
    {
        var id = Guid.NewGuid();
        var album = new Album { Id = id, Name = name, Artist = artist, Year = 2020, Tracks = new List<Track>() };
        var n = 1;
        foreach (var (title, trackArtist) in tracks)
            album.Tracks.Add(new Track
            {
                Id = Guid.NewGuid(), Title = title, Artist = trackArtist, AlbumArtist = artist, Album = name,
                AlbumId = id, TrackNumber = n++, DiscNumber = 1, Year = 2020, Duration = TimeSpan.FromMinutes(3),
            });
        album.TrackCount = album.Tracks.Count;
        return album;
    }

    internal static Artist A(string name, int tracks = 2) =>
        new() { Id = LibraryService.ComputeArtistId(name), Name = name, TrackCount = tracks, AlbumCount = 1 };

    /// <summary>"Adele" and "Bjork" each release an album; Bjork's second song is a duet credited
    /// "Bjork feat. Adele", so it is on both artists' pages.</summary>
    private static FakeLibraryService DuetLibrary()
    {
        var adele = MakeAlbum("Twenty One", "Adele", ("a1", "Adele"), ("a2", "Adele"));
        var bjork = MakeAlbum("Homogenic", "Bjork", ("b1", "Bjork"), ("duet", "Bjork feat. Adele"));
        var lib = new FakeLibraryService();
        ((List<Album>)lib.Albums).AddRange(new[] { adele, bjork });
        lib.TrackList.AddRange(adele.Tracks);
        lib.TrackList.AddRange(bjork.Tracks);
        lib.ArtistList.AddRange(new[] { A("Adele"), A("Bjork") });
        return lib;
    }

    /// <summary><paramref name="count"/> artists "Artist 000".., one two-song album each.</summary>
    private static FakeLibraryService ManyArtists(int count)
    {
        var lib = new FakeLibraryService();
        var albums = new List<Album>();
        for (var i = 0; i < count; i++)
        {
            var name = $"Artist {i:D3}";
            var album = MakeAlbum($"Album {i:D3}", name, ("one", name), ("two", name));
            albums.Add(album);
            lib.TrackList.AddRange(album.Tracks);
            lib.ArtistList.Add(A(name));
        }
        ((List<Album>)lib.Albums).AddRange(albums);
        return lib;
    }

    internal static void Pump(int n = 4)
    {
        for (var i = 0; i < n; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    internal static async Task PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Pump(1);
            await Task.Delay(5);
        }
        Pump(4);
    }

    internal static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    /// <summary>An active Artists page whose Add to Playlist dialog is recorded, not shown.</summary>
    private async Task<(LibraryArtistsViewModel vm, List<List<Track>> opened)> ActivePage(FakeLibraryService lib, string viewMode = "grid")
    {
        var vm = new LibraryArtistsViewModel(lib, favoriteArtists: NewFavorites()) { ViewMode = viewMode };
        var opened = new List<List<Track>>();
        vm.OpenAddToPlaylist = tracks => { opened.Add(tracks.ToList()); return Task.CompletedTask; };
        vm.IsActive = true;
        await PumpUntil(() => vm.ListRows.Count == lib.ArtistList.Count);
        return (vm, opened);
    }

    private static Artist Shown(LibraryArtistsViewModel vm, string name) => vm.ShownArtists.Single(a => a.Name == name);

    // ── 1. Add to Playlist: the songs Play All plays, no song twice ──

    [AvaloniaFact]
    public async Task AddToPlaylist_OneArtist_GivesThePlayAllSongs()
    {
        var lib = DuetLibrary();
        var (vm, opened) = await ActivePage(lib);

        vm.AddArtistToPlaylistCommand.Execute(Shown(vm, "Adele"));
        await PumpUntil(() => opened.Count == 1);

        // The artist page's Play All order: the release, then the song she is featured on.
        var expected = ArtistDetailViewModel.AllTracksOf(lib.Albums, "Adele");
        Assert.Equal(new[] { "a1", "a2", "duet" }, expected.Select(t => t.Title));
        Assert.Equal(expected, Assert.Single(opened));
    }

    [AvaloniaFact]
    public async Task AddToPlaylist_TwoSelectedArtists_ShareASong_ItIsAddedOnce_InPageOrder()
    {
        var lib = DuetLibrary();
        var (vm, opened) = await ActivePage(lib);
        var adele = Shown(vm, "Adele");
        var bjork = Shown(vm, "Bjork");
        // Selected Bjork first: the order is the page's (A to Z), not the click order.
        vm.SelectedArtists.Add(bjork);
        vm.SelectedArtists.Add(adele);
        vm.SelectionEdited();
        Assert.Equal(2, vm.Selection.Count);
        Assert.True(vm.Selection.IsBarShown);

        vm.AddArtistToPlaylistCommand.Execute(bjork);
        await PumpUntil(() => opened.Count == 1);

        var titles = Assert.Single(opened).Select(t => t.Title).ToList();
        _out.WriteLine(string.Join(", ", titles));
        Assert.Equal(new[] { "a1", "a2", "duet", "b1" }, titles);
        Assert.Equal(titles.Count, opened[0].Select(t => t.Id).Distinct().Count());
        // The menu used the selection up.
        Assert.Empty(vm.SelectedArtists);
        Assert.Equal(0, vm.Selection.Count);
    }

    [AvaloniaFact]
    public async Task AddToPlaylist_OnAnArtistOutsideTheSelection_TakesThatArtistAlone_AndKeepsTheSelection()
    {
        var (vm, opened) = await ActivePage(ManyArtists(5));
        vm.SelectedArtists.Add(Shown(vm, "Artist 000"));
        vm.SelectedArtists.Add(Shown(vm, "Artist 001"));
        vm.SelectionEdited();

        vm.AddArtistToPlaylistCommand.Execute(Shown(vm, "Artist 004"));
        await PumpUntil(() => opened.Count == 1);

        Assert.All(opened[0], t => Assert.Equal("Artist 004", t.Artist));
        Assert.Equal(2, vm.SelectedArtists.Count);
    }

    [AvaloniaFact]
    public async Task SelectionBar_AddToPlaylist_UsesTheSelectedArtistsSongs_AndHasNoFavoritesButton()
    {
        var lib = DuetLibrary();
        var (vm, opened) = await ActivePage(lib);
        Assert.False(vm.Selection.CanFavorite);
        vm.SelectedArtists.UnionWith(vm.ShownArtists);
        vm.SelectionEdited();

        await vm.AddSelectionToPlaylistAsync(vm.SelectedTracks());

        Assert.Equal(new[] { "a1", "a2", "duet", "b1" }, Assert.Single(opened).Select(t => t.Title));
    }

    [AvaloniaFact]
    public void ArtistPage_HeaderMenu_HasAddToPlaylist_BoundToThePlayAllSongs()
    {
        EnsureAppStyles();
        var lib = DuetLibrary();
        var persistence = new TestPersistenceService();
        var vm = new ArtistDetailViewModel("Adele", lib, new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService()),
            sidebar: new SidebarViewModel(persistence, lib));
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window { Width = 1280, Height = 900, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var header = Loc.T("ArtistDetail.AddPlaylist");
            var owner = view.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Flyout is MenuFlyout f && f.Items.OfType<MenuItem>().Any(m => Equals(m.Header, header)));
            // The flyout's rows bind their commands when it opens.
            var flyout = (MenuFlyout)owner.Flyout!;
            flyout.ShowAt(owner);
            Dispatcher.UIThread.RunJobs();
            var item = flyout.Items.OfType<MenuItem>().Single(m => Equals(m.Header, header));
            Assert.Same(vm.AddAllToPlaylistCommand, item.Command);
            flyout.Hide();
            Assert.True(item.Command!.CanExecute(null));
            Assert.Equal(new[] { "a1", "a2", "duet" }, vm.GetAllTracks().Select(t => t.Title));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void ArtistTileMenu_AddToPlaylistAndSelect_AreBoundToTheArtist_SelectHiddenOnceSelected()
    {
        EnsureAppStyles();
        var none = new RelayCommand<Artist>(_ => { });
        var menu = new LibraryArtistsView.ArtistTileMenu(new Border(), none, none, none, none, none);
        var artist = new Artist { Name = "Tester" };
        menu.Bind(artist);
        Assert.False(menu.AddToPlaylist.IsVisible); // not wired yet
        Assert.False(menu.Select.IsVisible);

        var add = new RelayCommand<Artist>(_ => { });
        var select = new RelayCommand<Artist>(_ => { });
        menu.BindSelection(artist, add, select, isSelected: false);
        Assert.True(menu.AddToPlaylist.IsVisible);
        Assert.Same(add, menu.AddToPlaylist.Command);
        Assert.Same(artist, menu.AddToPlaylist.CommandParameter);
        Assert.Equal(Loc.T("ArtistDetail.AddPlaylist"), menu.AddToPlaylist.Header);
        Assert.True(menu.Select.IsVisible);
        Assert.Same(artist, menu.Select.CommandParameter);
        // The "Set as Favorite" row is still there, after the two new rows.
        var rows = menu.Menu.Items.OfType<MenuItem>().ToList();
        Assert.True(rows.IndexOf(menu.AddToPlaylist) < rows.IndexOf(menu.Favorite));

        menu.BindSelection(artist, add, select, isSelected: true);
        Assert.False(menu.Select.IsVisible);
    }

    // ── 2. Multi-select: kept by artist, through rebuilds ──

    [AvaloniaFact]
    public async Task Selection_IsKeptThroughRebuilds_UnderTheNewArtistObjects_AndDropsWhatIsNoLongerShown()
    {
        var lib = ManyArtists(6);
        var (vm, _) = await ActivePage(lib);
        vm.SelectedArtists.Add(Shown(vm, "Artist 002"));
        vm.SelectedArtists.Add(Shown(vm, "Artist 004"));
        vm.RangeAnchor = Shown(vm, "Artist 004");
        vm.SelectionEdited();
        var repaints = 0;
        vm.ArtistSelectionChanged += (_, _) => repaints++;

        // A favorite toggle re-sorts the rows (the favorites float to the top).
        vm.ToggleFavoriteArtist(Shown(vm, "Artist 004"));
        Assert.Equal(new[] { "Artist 002", "Artist 004" }, vm.FavoriteArtists.Names); // the whole selection
        await PumpUntil(() => vm.ShownArtists[1].Name == "Artist 004");
        Assert.Equal(new[] { "Artist 002", "Artist 004" }, vm.SelectedInOrder().Select(a => a.Name).OrderBy(n => n));

        // A library update hands over new Artist objects: the selection moves onto them.
        var oldObjects = vm.SelectedArtists.ToList();
        var fresh = lib.ArtistList.Select(a => A(a.Name)).ToList();
        lib.ArtistList.Clear();
        lib.ArtistList.AddRange(fresh);
        lib.RaiseLibraryUpdated();
        await PumpUntil(() => vm.ShownArtists.All(a => fresh.Contains(a)));
        Assert.Equal(2, vm.SelectedArtists.Count);
        Assert.All(vm.SelectedArtists, a => Assert.Contains(vm.ShownArtists, s => ReferenceEquals(s, a)));
        Assert.DoesNotContain(oldObjects, vm.SelectedArtists.Contains);
        Assert.Same(Shown(vm, "Artist 004"), vm.RangeAnchor);
        Assert.Equal(2, vm.Selection.Count);
        Assert.True(repaints >= 1);

        // A search that hides one drops it: it must not ride along unseen into a command.
        vm.ApplyFilter("Artist 002");
        await PumpUntil(() => vm.ListRows.Count == 1);
        Assert.Equal("Artist 002", Assert.Single(vm.SelectedArtists).Name);
        Assert.Equal(1, vm.Selection.Count);
    }

    // ── 2. Multi-select in the view ──

    internal static Point Centre(Visual v, Window win) =>
        v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), win)!.Value;

    internal static void Click(Window win, Point p, RawInputModifiers mods = RawInputModifiers.None)
    {
        win.MouseDown(p, MouseButton.Left, mods);
        win.MouseUp(p, MouseButton.Left, mods);
        Pump(2);
    }

    private static Button Tile(LibraryArtistsView view, string name) =>
        view.ArtistListBox.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Classes.Contains("artist-tile") && b.IsEffectivelyVisible && (b.DataContext as Artist)?.Name == name);

    private static bool Painted(Button tile) => (tile.Parent as Panel)?.Classes.Contains("ctrl-selected") == true;

    private static string[] Selected(LibraryArtistsViewModel vm) => vm.SelectedArtists.Select(a => a.Name).OrderBy(n => n).ToArray();

    private async Task<(LibraryArtistsViewModel vm, LibraryArtistsView view, Window win, List<List<Track>> opened)> Mount(int artists, string viewMode = "grid")
    {
        EnsureAppStyles();
        var (vm, opened) = await ActivePage(ManyArtists(artists), viewMode);
        var view = new LibraryArtistsView { DataContext = vm };
        var win = new Window { Width = 1500, Height = 900, Content = view };
        win.Show();
        await PumpUntil(() => viewMode == "list"
            ? view.ArtistTable.GetRealizedContainers().Any()
            : view.ArtistListBox.GetVisualDescendants().OfType<Button>().Any(b => b.Classes.Contains("artist-tile")));
        return (vm, view, win, opened);
    }

    [AvaloniaFact]
    public async Task Grid_CtrlClickToggles_ShiftClickRanges_CtrlA_Esc_AndAPlainClickStillOpens()
    {
        var (vm, view, win, _) = await Mount(30);
        try
        {
            Artist? opened = null;
            vm.ArtistOpened += (_, a) => opened = a;

            Click(win, Centre(Tile(view, "Artist 001"), win), RawInputModifiers.Control);
            Assert.Equal(new[] { "Artist 001" }, Selected(vm));
            Assert.True(Painted(Tile(view, "Artist 001")));
            Assert.Null(opened);

            Click(win, Centre(Tile(view, "Artist 004"), win), RawInputModifiers.Shift);
            Assert.Equal(new[] { "Artist 001", "Artist 002", "Artist 003", "Artist 004" }, Selected(vm));
            Assert.True(Painted(Tile(view, "Artist 003")));
            Assert.Equal(4, vm.Selection.Count);
            Assert.True(view.SelectionBar.FindControl<Border>("Bar")!.Classes.Contains("visible"));
            Assert.False(view.SelectionBar.FindControl<Button>("FavoriteButton")!.IsVisible);
            Assert.Null(opened);

            // Ctrl+click on a selected one takes it out.
            Click(win, Centre(Tile(view, "Artist 002"), win), RawInputModifiers.Control);
            Assert.Equal(new[] { "Artist 001", "Artist 003", "Artist 004" }, Selected(vm));
            Assert.False(Painted(Tile(view, "Artist 002")));

            // Ctrl+A: every artist, also the ones scrolled out of view; Esc clears.
            win.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control); Pump(2);
            Assert.Equal(30, vm.SelectedArtists.Count);
            win.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); Pump(2);
            Assert.Empty(vm.SelectedArtists);
            Assert.False(Painted(Tile(view, "Artist 001")));

            // A plain click opens the artist and drops the selection.
            Click(win, Centre(Tile(view, "Artist 001"), win), RawInputModifiers.Control);
            Click(win, Centre(Tile(view, "Artist 005"), win));
            Assert.Equal("Artist 005", opened?.Name);
            Assert.Empty(vm.SelectedArtists);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Grid_ClickBesideThePortraits_Clears_AndADragFromThereSelectsWhatItSweeps()
    {
        var (vm, view, win, _) = await Mount(30);
        try
        {
            Artist? opened = null;
            vm.ArtistOpened += (_, a) => opened = a;
            var band = view.FindControl<Border>("BandRect")!;
            var first = Tile(view, "Artist 000");
            var columns = vm.GridColumns;

            // Start left of the first portrait (the page margin), end on the second row's second one.
            var start = new Point(4, first.TranslatePoint(new Point(0, 20), win)!.Value.Y);
            var end = Centre(Tile(view, vm.ShownArtists[columns + 1].Name), win);
            win.MouseDown(start, MouseButton.Left); Pump(1);
            for (var k = 1; k <= 6; k++)
            {
                win.MouseMove(new Point(start.X + (end.X - start.X) * k / 6, start.Y + (end.Y - start.Y) * k / 6), RawInputModifiers.LeftMouseButton);
                Pump(1);
            }
            Assert.True(band.IsVisible);
            win.MouseUp(end, MouseButton.Left); Pump(2);
            Assert.False(band.IsVisible);
            var expected = new[] { 0, 1, columns, columns + 1 }.Select(i => vm.ShownArtists[i].Name).OrderBy(n => n).ToArray();
            Assert.Equal(expected, Selected(vm));
            Assert.True(Painted(Tile(view, vm.ShownArtists[columns].Name)));
            Assert.Equal(4, vm.Selection.Count);
            Assert.Null(opened);

            // A click in the gap beside the portraits clears and opens nothing.
            Click(win, start);
            Assert.Empty(vm.SelectedArtists);
            Assert.Null(opened);
        }
        finally { win.Close(); }
    }

    /// <summary>Owner 12-17: the selection bar lost its X. The Artists page puts it down without it
    /// in both looks: Esc (OnViewKeyDown) and a click beside the portraits or below the rows
    /// (OnViewPointerPressed / OnListPointerPressed).</summary>
    [AvaloniaTheory]
    [InlineData("grid")]
    [InlineData("list")]
    public async Task SelectionBar_HasNoX_EscAndAClickBesideTheArtists_PutItDown(string viewMode)
    {
        var (vm, view, win, _) = await Mount(3, viewMode);
        try
        {
            Assert.Null(view.SelectionBar.FindControl<Button>("ClearButton"));
            Control Item(string name) => viewMode == "list"
                ? view.ArtistTable.GetRealizedContainers().OfType<ListBoxItem>().Single(r => (r.DataContext as ArtistListRow)?.Name == name)
                : Tile(view, name);
            void SelectTwo()
            {
                Click(win, Centre(Item("Artist 000"), win), RawInputModifiers.Control);
                Click(win, Centre(Item("Artist 001"), win), RawInputModifiers.Control);
                Assert.True(vm.Selection.IsBarShown);
            }

            SelectTwo();
            win.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); Pump(2);
            Assert.False(vm.Selection.IsBarShown);
            Assert.Empty(vm.SelectedArtists);

            SelectTwo();
            // Below the last of the three: empty page.
            var last = Item("Artist 002");
            Click(win, last.TranslatePoint(new Point(last.Bounds.Width / 2, last.Bounds.Height + 60), win)!.Value);
            Assert.False(vm.Selection.IsBarShown);
            Assert.Empty(vm.SelectedArtists);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Grid_SelectionPaint_SurvivesAFavoriteToggleRebuild()
    {
        var (vm, view, win, _) = await Mount(20);
        try
        {
            Click(win, Centre(Tile(view, "Artist 003"), win), RawInputModifiers.Control);
            Click(win, Centre(Tile(view, "Artist 007"), win), RawInputModifiers.Control);

            vm.ToggleFavoriteArtist(Shown(vm, "Artist 007"));
            await PumpUntil(() => vm.ShownArtists[0].Name == "Artist 007");
            Pump(4);

            Assert.Equal(new[] { "Artist 003", "Artist 007" }, Selected(vm));
            Assert.True(Painted(Tile(view, "Artist 007")));
            Assert.True(Painted(Tile(view, "Artist 003")));
            Assert.False(Painted(Tile(view, "Artist 000")));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Grid_TileMenu_AddToPlaylist_OnASelectedArtist_AddsEverySelectedArtistsSongs()
    {
        var (vm, view, win, opened) = await Mount(10);
        try
        {
            Click(win, Centre(Tile(view, "Artist 001"), win), RawInputModifiers.Control);
            Click(win, Centre(Tile(view, "Artist 002"), win), RawInputModifiers.Control);

            var tile = Tile(view, "Artist 002");
            var p = Centre(tile, win);
            win.MouseDown(p, MouseButton.Right);
            win.MouseUp(p, MouseButton.Right);
            Pump(3);
            var menu = tile.ContextMenu!;
            Assert.True(menu.IsOpen);
            var add = menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, Loc.T("ArtistDetail.AddPlaylist")));
            Assert.True(add.IsVisible);
            // Select is offered only for an artist not selected yet.
            Assert.False(menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, Loc.T("Menu.Select"))).IsVisible);
            add.Command!.Execute(add.CommandParameter);
            menu.Close();
            await PumpUntil(() => opened.Count == 1);

            Assert.Equal(new[] { "Artist 001", "Artist 001", "Artist 002", "Artist 002" }, opened[0].Select(t => t.Artist));
            Assert.Empty(vm.SelectedArtists);
            Pump(2);
            Assert.False(Painted(Tile(view, "Artist 001")));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task List_ClickSelectsOne_CtrlAndShiftAdd_KeysMoveIt_AndTheRowMenuActsOnTheSelection()
    {
        var (vm, view, win, opened) = await Mount(40, viewMode: "list");
        try
        {
            ListBoxItem Row(string name) => view.ArtistTable.GetRealizedContainers().OfType<ListBoxItem>()
                .Single(r => (r.DataContext as ArtistListRow)?.Name == name);
            bool RowPainted(string name) => Row(name).Classes.Contains("ctrl-selected");

            Click(win, Centre(Row("Artist 002"), win));
            Assert.Equal(new[] { "Artist 002" }, Selected(vm));
            Assert.True(RowPainted("Artist 002"));
            Assert.Equal(2, view.ArtistTable.SelectedIndex);
            Assert.False(vm.Selection.IsBarShown); // one row: no bar, as in the Songs list

            Click(win, Centre(Row("Artist 005"), win), RawInputModifiers.Shift);
            Assert.Equal(new[] { "Artist 002", "Artist 003", "Artist 004", "Artist 005" }, Selected(vm));
            Click(win, Centre(Row("Artist 009"), win), RawInputModifiers.Control);
            Assert.Equal(5, vm.SelectedArtists.Count);
            Assert.True(RowPainted("Artist 009"));
            Assert.True(vm.Selection.IsBarShown);
            Assert.Contains("sel-multi", view.ArtistTable.Classes); // two or more rows: the outline

            // Right-click on a selected row: its menu's Add to Playlist takes all five.
            var row = Row("Artist 004");
            var p = Centre(row, win);
            win.MouseDown(p, MouseButton.Right);
            win.MouseUp(p, MouseButton.Right);
            Pump(3);
            Assert.Equal(5, vm.SelectedArtists.Count); // a right press keeps the selection
            var menu = row.ContextMenu!;
            var add = menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, Loc.T("ArtistDetail.AddPlaylist")));
            add.Command!.Execute(add.CommandParameter);
            menu.Close();
            await PumpUntil(() => opened.Count == 1);
            Assert.Equal(10, opened[0].Count);
            Assert.Equal(new[] { "Artist 002", "Artist 003", "Artist 004", "Artist 005", "Artist 009" },
                opened[0].Select(t => t.Artist).Distinct());

            // The arrow keys move the one selected row; Ctrl+A and Esc as in the grid.
            Click(win, Centre(Row("Artist 001"), win));
            win.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None); Pump(2);
            Assert.Equal(new[] { "Artist 002" }, Selected(vm));
            Assert.DoesNotContain("sel-multi", view.ArtistTable.Classes); // one row: the quiet fill alone
            Assert.True(RowPainted("Artist 002"));
            Assert.False(RowPainted("Artist 001"));
            win.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control); Pump(2);
            Assert.Equal(40, vm.SelectedArtists.Count);
            win.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); Pump(2);
            Assert.Empty(vm.SelectedArtists);
            Assert.False(RowPainted("Artist 002"));
        }
        finally { win.Close(); }
    }
}
