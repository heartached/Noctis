using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-18 Favorites page sweep: the order of the grid (newest favourite first, a batch in
/// library order) and coming back to the page.
/// </summary>
public class FavoritesPageOrderTests1218d
{
    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static FavoritesViewModel NewVm(FakeLibraryService lib, FakeAudioPlayer? audio = null)
    {
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(audio ?? new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        return new FavoritesViewModel(player, lib, persistence, new SidebarViewModel(persistence, lib),
            new SettingsViewModel(persistence, lib, new NoOpPlayHistory()));
    }

    /// <summary>One album of <paramref name="count"/> songs, in disc/track order, in the library.</summary>
    private static List<Track> AddAlbum(FakeLibraryService lib, string name, int count)
    {
        var album = new Album { Id = Guid.NewGuid(), Name = name, Artist = "Artist" };
        for (var i = 1; i <= count; i++)
        {
            var t = new Track
            {
                Id = Guid.NewGuid(), Title = $"{name} {i}", Artist = "Artist", Album = name, AlbumArtist = "Artist",
                AlbumId = album.Id, TrackNumber = i, DiscNumber = 1, FilePath = $"/music/{name}/{i}.mp3",
                Duration = TimeSpan.FromMinutes(3),
            };
            album.Tracks.Add(t);
            lib.TrackList.Add(t);
        }
        ((List<Album>)lib.Albums).Add(album);
        return album.Tracks;
    }

    private static string[] Shown(FavoritesViewModel vm) => vm.FavoriteItems.Select(i => i.Title).ToArray();

    /// <summary>
    /// Several songs favourited in one go (a selection's Add to Favorites, the phone's star on an
    /// album, a sync) are stamped one after another, a few ticks apart. The grid showed them
    /// backwards (track 5, 4, 3, 2, 1) and Play All played them so, though the page means a batch
    /// to keep its library order (the sort's own comment). Favourites given apart still come
    /// newest first.
    /// </summary>
    [AvaloniaFact]
    public void ABatchOfFavorites_KeepsLibraryOrder_SeparateOnesStayNewestFirst()
    {
        var lib = new FakeLibraryService();
        var songs = AddAlbum(lib, "Batch", 6);      // 5 of 6: songs, not one album card
        var older = AddAlbum(lib, "Older", 3)[0];
        var newer = AddAlbum(lib, "Newer", 3)[0];

        var t0 = DateTime.UtcNow.AddHours(-2);
        older.IsFavorite = true; older.FavoritedAt = t0;
        // The batch, as the setter stamps it: the same moment, a tick or a few apart, in library order.
        for (var i = 0; i < 5; i++) { songs[i].IsFavorite = true; songs[i].FavoritedAt = t0.AddMinutes(30).AddTicks(i * 37); }
        newer.IsFavorite = true; newer.FavoritedAt = t0.AddHours(1);

        var vm = NewVm(lib);
        vm.Refresh();

        Assert.Equal(new[] { "Newer 1", "Batch 1", "Batch 2", "Batch 3", "Batch 4", "Batch 5", "Older 1" }, Shown(vm));
    }

    /// <summary>The same through the real setter: the songs favourited in one loop, as the Songs
    /// page's selection bar does it (TrackSelectionActions.AddToFavoritesAsync).</summary>
    [AvaloniaFact]
    public async Task ASelectionAddedToFavorites_ShowsInLibraryOrder()
    {
        var lib = new FakeLibraryService();
        var songs = AddAlbum(lib, "Batch", 8);
        var vm = NewVm(lib);
        vm.IsActive = true;

        await TrackSelectionActions.AddToFavoritesAsync(lib, songs.Take(6).ToList());
        Dispatcher.UIThread.RunJobs();
        vm.Refresh();

        Assert.Equal(songs.Take(6).Select(t => t.Title).ToArray(), Shown(vm));
    }

    // ── Coming back to the page ──

    private static void EnsureAppStyles()
    {
        var app = Avalonia.Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static void Pump(int n = 4)
    {
        for (var i = 0; i < n; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    /// <summary>
    /// Leaving the page scrolled far down and coming back after favourites went elsewhere (the
    /// grid is shorter than the saved offset): the grid is hidden until the restore lands and
    /// must show again, not stay blank until something else lays the page out.
    /// </summary>
    [AvaloniaFact]
    public async Task ComingBack_AfterTheGridGotShorter_ShowsTheGrid()
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        var songs = new List<Track>();
        for (var i = 0; i < 150; i++)
        {
            var t = new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = "Artist", Album = $"Single {i}", AlbumArtist = "Artist",
                AlbumId = Guid.NewGuid(), FilePath = $"/music/{i}.mp3", Duration = TimeSpan.FromMinutes(3), IsFavorite = true,
            };
            lib.TrackList.Add(t);
            songs.Add(t);
        }
        var vm = NewVm(lib);
        vm.IsActive = true;
        var view = new FavoritesView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        Pump(8);
        var list = view.FindControl<ListBox>("FavoritesList")!;
        var sv = list.FindDescendantOfType<ScrollViewer>()!;
        sv.Offset = new Avalonia.Vector(0, Math.Max(0, sv.Extent.Height - sv.Viewport.Height));
        Pump(8);
        Assert.True(sv.Offset.Y > 1000, $"scrolled to {sv.Offset.Y}");
        var scrolled = sv.Offset.Y;

        // Away and back with nothing changed: the same place, shown.
        vm.IsActive = false;
        win.Content = null;
        Pump(4);
        vm.IsActive = true;
        win.Content = view;
        var until = Environment.TickCount64 + 800;
        while (Environment.TickCount64 < until) { Pump(1); await Task.Delay(10); }
        sv = list.FindDescendantOfType<ScrollViewer>()!;
        Assert.Equal(scrolled, sv.Offset.Y, 0);
        Assert.Equal(1, list.Opacity);

        // Away: most favourites go (hearts taken off elsewhere).
        vm.IsActive = false;
        win.Content = null;
        Pump(4);
        Assert.True(vm.SavedScrollOffset > 1000);
        foreach (var t in songs.Skip(10)) t.IsFavorite = false;
        lib.NotifyFavoritesChanged(songs.Skip(10).ToList());

        // Back.
        vm.IsActive = true;
        win.Content = view;
        var deadline = Environment.TickCount64 + 1500;
        while (Environment.TickCount64 < deadline) { Pump(1); await Task.Delay(10); }

        Assert.Equal(10, vm.FavoriteItems.Count);
        Assert.Equal(1, list.Opacity);
        win.Close();
    }

    /// <summary>
    /// The tile's hover dots open the menu a right-click opens, on the Ctrl-selection the tile is
    /// in (OnTileMoreClick: "OpenItemMenu also pushes the current selection"). The press on the
    /// dots ran the tile's plain-press rule first, which put the selection down on release, so
    /// the menu acted on that one song only.
    /// </summary>
    [AvaloniaFact]
    public async Task TheDotsOnASelectedTile_OpenTheMenuOnTheWholeSelection()
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        for (var i = 0; i < 6; i++)
            lib.TrackList.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = "Artist", Album = $"Single {i}", AlbumArtist = "Artist",
                AlbumId = Guid.NewGuid(), FilePath = $"/music/{i}.mp3", Duration = TimeSpan.FromMinutes(3), IsFavorite = true,
            });
        var vm = NewVm(lib);
        vm.IsActive = true;
        var view = new FavoritesView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        Pump(8);
        await Task.Delay(50);
        Pump(4);

        Button TileOf(int index)
        {
            var item = vm.FavoriteItemRows.SelectMany(r => r.Items).ElementAt(index);
            return view.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("album-tile") && b.IsEffectivelyVisible && ReferenceEquals(b.DataContext, item));
        }
        Avalonia.Point Centre(Avalonia.Visual v) => v.TranslatePoint(new Avalonia.Point(v.Bounds.Width / 2, v.Bounds.Height / 2), win)!.Value;
        void Click(Avalonia.Point p, Avalonia.Input.RawInputModifiers mods = Avalonia.Input.RawInputModifiers.None)
        {
            win.MouseMove(p, mods); Pump(1);
            win.MouseDown(p, Avalonia.Input.MouseButton.Left, mods); Pump(1);
            win.MouseUp(p, Avalonia.Input.MouseButton.Left, mods); Pump(2);
        }

        Click(Centre(TileOf(0)), Avalonia.Input.RawInputModifiers.Control);
        Click(Centre(TileOf(1)), Avalonia.Input.RawInputModifiers.Control);
        Assert.Equal(2, view.GetSelectedTracks().Count);

        var dots = TileOf(1).GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("tile-more"));
        Click(Centre(dots));

        var menu = TileOf(1).ContextMenu;
        Assert.True(menu?.IsOpen == true, "the dots opened no menu");
        Assert.Equal(2, view.GetSelectedTracks().Count);
        Assert.Equal(2, vm.CtrlSelectedItems.Count);
        menu!.Close();
        win.Close();
    }

    /// <summary>
    /// The song menu stays open on Remove from Favorites (its row turns into Add to Favorites).
    /// Play in that same menu then played the FIRST favourite of the grid: the song was no longer
    /// in the list Play looks it up in, and a miss fell back to index 0. The picked song plays,
    /// as Shuffle from the same menu already does.
    /// </summary>
    [AvaloniaFact]
    public async Task PlayInTheMenu_AfterRemoveFromFavoritesThere_PlaysThatSong()
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        for (var i = 0; i < 4; i++)
            lib.TrackList.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = "Artist", Album = $"Single {i}", AlbumArtist = "Artist",
                AlbumId = Guid.NewGuid(), FilePath = $"/music/{i}.mp3", Duration = TimeSpan.FromMinutes(3), IsFavorite = true,
            });
        var audio = new FakeAudioPlayer();
        var vm = NewVm(lib, audio);
        vm.IsActive = true;
        var view = new FavoritesView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        Pump(8);
        await Task.Delay(50);
        Pump(4);

        var item = vm.FavoriteItemRows.SelectMany(r => r.Items).ElementAt(2);
        var song = item.Track!;
        var tile = view.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Classes.Contains("album-tile") && b.IsEffectivelyVisible && ReferenceEquals(b.DataContext, item));
        var p = tile.TranslatePoint(new Point(tile.Bounds.Width / 2, tile.Bounds.Height / 3), win)!.Value;
        win.MouseMove(p); Pump(1);
        win.MouseDown(p, Avalonia.Input.MouseButton.Right); Pump(1);
        win.MouseUp(p, Avalonia.Input.MouseButton.Right); Pump(2);
        var menu = tile.ContextMenu!;
        Assert.True(menu.IsOpen);
        // A row of the menu (a MenuItem, or one of the quick tiles at its top) by the command it runs.
        void Press(System.Windows.Input.ICommand inner)
        {
            foreach (var c in Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(menu).Prepend(menu))
            {
                var (command, parameter) = c switch
                {
                    MenuItem m when m.IsVisible => (m.Command, m.CommandParameter),
                    Button b when b.IsVisible => (b.Command, b.CommandParameter),
                    _ => (null, null),
                };
                if (command is FavoriteItemCommand f && ReferenceEquals(f.Inner, inner) && command.CanExecute(parameter))
                {
                    command.Execute(parameter);
                    Pump(4);
                    return;
                }
            }
            Assert.Fail("no such row in the menu");
        }

        Press(vm.RemoveItemFavoriteCommand);
        Assert.False(song.IsFavorite);
        Assert.DoesNotContain(vm.FavoriteItems, i => ReferenceEquals(i.Track, song));

        Press(vm.PlayItemCommand);

        Assert.Equal(song.FilePath, audio.PlayedPaths.LastOrDefault());
        menu.Close();
        win.Close();
    }

    /// <summary>Probe: taking a song out of Favorites deep down the grid keeps the scroll where it was.</summary>
    [AvaloniaFact]
    public async Task RemovingAFavorite_DeepInTheGrid_KeepsTheScroll()
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        for (var i = 0; i < 150; i++)
            lib.TrackList.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = "Artist", Album = $"Single {i}", AlbumArtist = "Artist",
                AlbumId = Guid.NewGuid(), FilePath = $"/music/{i}.mp3", Duration = TimeSpan.FromMinutes(3), IsFavorite = true,
            });
        var vm = NewVm(lib);
        vm.IsActive = true;
        var view = new FavoritesView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        Pump(8);
        var sv = view.FindControl<ListBox>("FavoritesList")!.FindDescendantOfType<ScrollViewer>()!;
        sv.Offset = new Vector(0, 3000);
        Pump(8);
        await Task.Delay(50);
        Pump(4);
        var before = sv.Offset.Y;
        Assert.True(before > 2500, $"scrolled to {before}");

        var visible = view.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Classes.Contains("album-tile") && b.IsEffectivelyVisible && b.DataContext is FavoriteItem)
            .Select(b => (FavoriteItem)b.DataContext!)
            .First(i => vm.FavoriteItems.IndexOf(i) > 40);
        await vm.RemoveItemFavoriteCommand.ExecuteAsync(visible);
        Pump(8);
        await Task.Delay(50);
        Pump(4);

        Assert.Equal(149, vm.FavoriteItems.Count);
        Assert.InRange(sv.Offset.Y, before - 1, before + 1);
        win.Close();
    }

    /// <summary>Probe: a heart given elsewhere while the page is open (the player bar, a sync on
    /// a background thread) shows the song once, first.</summary>
    [AvaloniaFact]
    public async Task AHeartGivenElsewhere_ShowsTheSongOnce_First()
    {
        var lib = new FakeLibraryService();
        var songs = AddAlbum(lib, "Album", 6);
        var older = AddAlbum(lib, "Older", 3);
        older[0].IsFavorite = true; older[0].FavoritedAt = DateTime.UtcNow.AddDays(-1);
        var vm = NewVm(lib);
        vm.IsActive = true;
        Assert.Equal(new[] { "Older 1" }, Shown(vm));

        songs[3].IsFavorite = true;
        await Task.Run(() => lib.NotifyFavoritesChanged(new[] { songs[3] }));
        lib.NotifyFavoritesChanged(new[] { songs[3] });
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(new[] { "Album 4", "Older 1" }, Shown(vm));
    }

    /// <summary>
    /// The library lists songs by their own artist, so a compilation's songs sit apart, by
    /// artist. Songs of one album favourited together (or old favourites with no time) showed
    /// in that artist order (track 3, 1, 2); they show in the album's disc and track order.
    /// </summary>
    [AvaloniaFact]
    public void SongsOfOneAlbum_FavoritedTogether_ShowInAlbumOrder()
    {
        var lib = new FakeLibraryService();
        var album = new Album { Id = Guid.NewGuid(), Name = "Hits", Artist = "Various Artists" };
        Track Song(string artist, int disc, int number) => new()
        {
            Id = Guid.NewGuid(), Title = $"{disc}-{number} {artist}", Artist = artist, Album = "Hits", AlbumArtist = "Various Artists",
            AlbumId = album.Id, DiscNumber = disc, TrackNumber = number, FilePath = $"/music/hits/{disc}-{number}.mp3",
            Duration = TimeSpan.FromMinutes(3),
        };
        // In library order: by the song's artist.
        var songs = new[] { Song("Abba", 2, 1), Song("Madonna", 1, 3), Song("Prince", 1, 1), Song("Queen", 1, 2), Song("Zappa", 2, 2) };
        album.Tracks.AddRange(songs.OrderBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber));
        album.Tracks.Add(Song("Yes", 2, 3)); // not a favourite: the songs show one by one
        ((List<Album>)lib.Albums).Add(album);
        lib.TrackList.AddRange(songs);
        lib.TrackList.Add(album.Tracks[^1]);
        foreach (var t in songs) { t.IsFavorite = true; t.FavoritedAt = null; } // old favourites, no time

        var vm = NewVm(lib);
        vm.Refresh();

        Assert.Equal(new[] { "1-1 Prince", "1-2 Queen", "1-3 Madonna", "2-1 Abba", "2-2 Zappa" }, Shown(vm));
    }
}
