using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using T = Noctis.Tests.ArtistsToPlaylistTests;

namespace Noctis.Tests;

/// <summary>
/// GitHub #318 "where does it end up when you add an artist to favourites?": the favorite
/// artists show on the Favorites page as a row of round portraits above the songs and albums,
/// follow a star given anywhere, and keep the page's empty states honest.
/// </summary>
public class FavoriteArtistsOnFavoritesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "fa318-" + Guid.NewGuid().ToString("N"));

    public FavoriteArtistsOnFavoritesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private FavoriteArtistsService NewFavorites() => new(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json"));

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private (FavoritesViewModel favorites, LibraryArtistsViewModel artists, FakeLibraryService lib) FavoritesWith(params string[] favoriteArtists)
    {
        var lib = new FakeLibraryService();
        foreach (var name in new[] { "Adele", "Bjork", "Caribou", "Drake" })
        {
            var album = T.MakeAlbum(name + " LP", name, ("s1", name), ("s2", name));
            ((List<Album>)lib.Albums).Add(album);
            lib.TrackList.AddRange(album.Tracks);
            lib.ArtistList.Add(T.A(name));
        }
        var store = NewFavorites();
        foreach (var name in favoriteArtists) store.SetFavorite(name, true);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var artists = new LibraryArtistsViewModel(lib, player, favoriteArtists: store);
        var favorites = new FavoritesViewModel(player, lib, persistence, new SidebarViewModel(persistence, lib),
            new SettingsViewModel(persistence, lib, new NoOpPlayHistory()));
        favorites.SetFavoriteArtists(artists, images: null);
        return (favorites, artists, lib);
    }

    [AvaloniaFact]
    public void Favorites_OnlyFavoriteArtists_ShowTheRow_NotTheEmptyState_AndTheSearchFiltersThem()
    {
        var (favorites, _, _) = FavoritesWith("drake", "Bjork");
        favorites.Refresh();

        // A to Z, the library's artist objects (the stored name's case does not matter).
        Assert.Equal(new[] { "Bjork", "Drake" }, favorites.FavoriteArtists.Select(a => a.Name));
        Assert.True(favorites.HasFavoriteArtists);
        Assert.Empty(favorites.FavoriteItems);
        Assert.False(favorites.ShowNoFavorites);
        Assert.False(favorites.ShowNoResults);

        favorites.ApplyFilter("dra");
        Assert.Equal(new[] { "Drake" }, favorites.FavoriteArtists.Select(a => a.Name));
        Assert.False(favorites.ShowNoResults);

        favorites.ApplyFilter("zzz");
        Assert.Empty(favorites.FavoriteArtists);
        Assert.False(favorites.HasFavoriteArtists);
        Assert.True(favorites.ShowNoResults);
        Assert.False(favorites.ShowNoFavorites);

        favorites.ApplyFilter(string.Empty);
        Assert.Equal(2, favorites.FavoriteArtists.Count);
    }

    [AvaloniaFact]
    public void Favorites_NoFavoritesAtAll_StillShowsTheEmptyState_AndNoRow()
    {
        var (favorites, _, _) = FavoritesWith();
        favorites.Refresh();
        Assert.False(favorites.HasFavoriteArtists);
        Assert.True(favorites.ShowNoFavorites);
    }

    [AvaloniaFact]
    public async Task Favorites_FollowAStarFromTheArtistsPage_AndFromAnArtistsPage_AndRemoveFromHere()
    {
        var (favorites, artists, lib) = FavoritesWith("Adele");
        favorites.IsActive = true;
        Assert.Equal(new[] { "Adele" }, favorites.FavoriteArtists.Select(a => a.Name));

        // A star on the Artists page.
        artists.ToggleFavoriteArtist(lib.ArtistList.Single(a => a.Name == "Caribou"));
        await T.PumpUntil(() => favorites.FavoriteArtists.Count == 2);
        Assert.Equal(new[] { "Adele", "Caribou" }, favorites.FavoriteArtists.Select(a => a.Name));

        // The heart on an artist's own page.
        var page = new ArtistDetailViewModel("Drake", lib, new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService()),
            artistsVm: artists);
        page.ToggleFavoriteCommand.Execute(null);
        await T.PumpUntil(() => favorites.FavoriteArtists.Count == 3);
        Assert.Contains(favorites.FavoriteArtists, a => a.Name == "Drake");

        // Remove from Favorites in the row's menu: gone here and from the Artists page's set.
        favorites.RemoveFavoriteArtistCommand.Execute(favorites.FavoriteArtists.Single(a => a.Name == "Adele"));
        await T.PumpUntil(() => favorites.FavoriteArtists.Count == 2);
        Assert.False(artists.IsFavoriteArtist("Adele"));
        Assert.DoesNotContain(favorites.FavoriteArtists, a => a.Name == "Adele");

        // The last one going leaves the onboarding hint.
        favorites.RemoveFavoriteArtistCommand.Execute(favorites.FavoriteArtists[0]);
        favorites.RemoveFavoriteArtistCommand.Execute(favorites.FavoriteArtists[^1]);
        await T.PumpUntil(() => favorites.FavoriteArtists.Count == 0);
        Assert.True(favorites.ShowNoFavorites);
    }

    [AvaloniaFact]
    public async Task FavoritesView_OnlyArtists_ShowsThePortraitRow_NotTheEmptyState_ClickOpens_RightClickGivesTheMenu()
    {
        T.EnsureAppStyles();
        var (favorites, artists, _) = FavoritesWith("Bjork", "Adele");
        string? openedArtist = null;
        favorites.SetViewArtistAction(name => openedArtist = name);
        favorites.Refresh();
        var view = new FavoritesView { DataContext = favorites };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        try
        {
            List<Button> Portraits() => view.FindControl<ItemsControl>("FavoriteArtistsList")!.GetVisualDescendants()
                .OfType<Button>().Where(b => b.Classes.Contains("artist-tile") && b.IsEffectivelyVisible).ToList();
            await T.PumpUntil(() => Portraits().Count == 2);

            Assert.True(view.FindControl<ScrollViewer>("FavoriteArtistsStrip")!.IsEffectivelyVisible);
            Assert.Equal(new[] { "Adele", "Bjork" }, Portraits().Select(b => ((Artist)b.DataContext!).Name));
            Assert.Equal(96, Portraits()[0].Bounds.Width, 0.5);
            // The "No favorite tracks yet" overlay stays hidden.
            var empty = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == Loc.T("Favorites.NoFavoriteTracksYet"));
            Assert.False(empty.IsEffectivelyVisible);

            T.Click(win, T.Centre(Portraits()[1], win));
            Assert.Equal("Bjork", openedArtist);

            var adele = Portraits()[0];
            var p = T.Centre(adele, win);
            win.MouseDown(p, MouseButton.Right);
            win.MouseUp(p, MouseButton.Right);
            T.Pump(3);
            var menu = adele.ContextMenu!;
            Assert.True(menu.IsOpen);
            var rows = menu.Items.OfType<MenuItem>().Where(m => m.IsVisible).Select(m => m.Header as string).ToList();
            Assert.Equal(new[] { Loc.T("ArtistDetail.AddPlaylist"), Loc.T("LibraryArtists.RemoveFromFavorites") }, rows);
            var remove = menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, Loc.T("LibraryArtists.RemoveFromFavorites")));
            remove.Command!.Execute(remove.CommandParameter);
            menu.Close();
            Assert.False(artists.IsFavoriteArtist("Adele"));

            // The page is not active here (no Changed-driven refresh): a refresh brings the row up to date.
            favorites.MarkDirty();
            favorites.Refresh();
            await T.PumpUntil(() => Portraits().Count == 1);
            Assert.Equal("Bjork", ((Artist)Portraits()[0].DataContext!).Name);

            // The last one gone: the row hides and the empty state is back.
            artists.ToggleFavoriteArtist(favorites.FavoriteArtists[0]);
            favorites.MarkDirty();
            favorites.Refresh();
            T.Pump(4);
            Assert.False(view.FindControl<ScrollViewer>("FavoriteArtistsStrip")!.IsEffectivelyVisible);
            Assert.True(empty.IsEffectivelyVisible);
        }
        finally { win.Close(); }
    }
}
