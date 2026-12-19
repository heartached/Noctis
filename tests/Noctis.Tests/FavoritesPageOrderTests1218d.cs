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

    private static FavoritesViewModel NewVm(FakeLibraryService lib)
    {
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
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
}
