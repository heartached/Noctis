using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-18 Playlists page sweep. The page sorts the sidebar's playlist rows by the shared
/// PlaylistsSortMode (GitHub #285), but it only re-sorted when a playlist was added or removed:
/// a rename, an Edit Playlist save or an add of songs made in the sidebar while the page was
/// open moved the sidebar row and left the tile where it was until the next visit.
/// </summary>
[Collection("Localization")]
public class PlaylistsPage1218dTests
{
    private sealed class Fixture
    {
        public FakeLibraryService Library { get; } = new();
        public TestPersistenceService Persistence { get; } = new();
        public SidebarViewModel Sidebar { get; }
        public LibraryPlaylistsViewModel Page { get; }

        public Fixture(params Playlist[] playlists)
        {
            Sidebar = new SidebarViewModel(Persistence, Library);
            var player = new PlayerViewModel(new FakeAudioPlayer(), Library, Persistence, new FakeAnimatedCoverService());
            Page = new LibraryPlaylistsViewModel(Sidebar, player, Library, Persistence);
            foreach (var pl in playlists)
            {
                Sidebar.Playlists.Add(pl);
                Sidebar.PlaylistItems.Add(new PlaylistNavItem
                {
                    Key = $"playlist:{pl.Id}", Label = pl.Name, PlaylistId = pl.Id, TrackCount = pl.TrackIds.Count,
                });
            }
            Sidebar.RebuildSidebarRows();
            Page.Refresh();
        }

        public List<string> Tiles => Page.FilteredPlaylists.Select(p => p.Label).ToList();
    }

    private static void InEnglish(Action body)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try { body(); }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void SortedByName_ASidebarRename_MovesTheTile() => InEnglish(() =>
    {
        var f = new Fixture(new Playlist { Name = "Bravo" }, new Playlist { Name = "Charlie" });
        f.Page.SetSortCommand.Execute("name");
        Assert.Equal(new[] { "Bravo", "Charlie" }, f.Tiles);

        f.Sidebar.RenamePlaylist(f.Sidebar.Playlists[1].Id, "Alpha").GetAwaiter().GetResult();

        Assert.Equal(new[] { "Alpha", "Bravo" }, f.Tiles);
    });

    [Fact]
    public void SortedByName_AnEditPlaylistSaveFromTheSidebar_MovesTheTile() => InEnglish(() =>
    {
        var f = new Fixture(new Playlist { Name = "Bravo" }, new Playlist { Name = "Charlie" });
        f.Page.SetSortCommand.Execute("name");
        var charlie = f.Sidebar.Playlists[1];
        var dialog = EditPlaylistDialogViewModel.ForPlaylist(charlie, f.Sidebar.PlaylistItems[1], f.Sidebar.GetFolderNames());

        f.Sidebar.ApplyPlaylistEditAsync(charlie, dialog, "Alpha", string.Empty).GetAwaiter().GetResult();

        Assert.Equal(new[] { "Alpha", "Bravo" }, f.Tiles);
    });

    [Fact]
    public void SortedByTrackCount_SongsAddedFromTheSidebar_MoveTheTile() => InEnglish(() =>
    {
        var f = new Fixture(new Playlist { Name = "Big", TrackIds = { Guid.NewGuid() } }, new Playlist { Name = "Small" });
        f.Page.SetSortCommand.Execute("tracks");
        Assert.Equal(new[] { "Big", "Small" }, f.Tiles);

        var songs = Enumerable.Range(0, 3).Select(i => new Track { Id = Guid.NewGuid(), Title = $"S{i}", FilePath = $"s{i}.mp3" }).ToList();
        f.Library.TrackList.AddRange(songs);
        f.Sidebar.AddTracksToPlaylist(f.Sidebar.Playlists[1].Id, songs).GetAwaiter().GetResult();

        Assert.Equal(new[] { "Small", "Big" }, f.Tiles);
    });

    [Fact]
    public void SearchActive_ARenameAwayFromTheQuery_DropsTheTile() => InEnglish(() =>
    {
        var f = new Fixture(new Playlist { Name = "Road Trip" }, new Playlist { Name = "Road Mix" });
        f.Page.ApplyFilter("road");
        Assert.Equal(2, f.Tiles.Count);

        f.Sidebar.RenamePlaylist(f.Sidebar.Playlists[1].Id, "Gym").GetAwaiter().GetResult();

        Assert.Equal(new[] { "Road Trip" }, f.Tiles);
    });

    private sealed class LoadingPersistence(List<Playlist> playlists) : TestPersistenceService
    {
        public override Task<List<Playlist>> LoadPlaylistsAsync() => Task.FromResult(playlists);
    }

    /// <summary>A smart playlist keeps rules, not ids: its tile (and sidebar row) built the cover
    /// collage from the empty id list and showed the plain icon, while its own page shows the
    /// covers of the songs the rules pick.</summary>
    [Fact]
    public void SmartPlaylistTile_ShowsTheCoversOfTheSongsItsRulesPick()
    {
        var library = new FakeLibraryService();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        library.TrackList.Add(new Track { Id = Guid.NewGuid(), Title = "One", Artist = "Kat", FilePath = "1.mp3", AlbumId = a, AlbumArtworkPath = "a.jpg" });
        library.TrackList.Add(new Track { Id = Guid.NewGuid(), Title = "Two", Artist = "Kat", FilePath = "2.mp3", AlbumId = b, AlbumArtworkPath = "b.jpg" });
        library.TrackList.Add(new Track { Id = Guid.NewGuid(), Title = "Other", Artist = "Zed", FilePath = "3.mp3", AlbumId = Guid.NewGuid(), AlbumArtworkPath = "z.jpg" });
        var smart = new Playlist
        {
            Name = "Kat", IsSmartPlaylist = true, MatchAll = true,
            Rules = { new SmartPlaylistRule { Field = RuleField.Artist, Operator = RuleOperator.Equals, Value = "Kat" } },
        };
        var sidebar = new SidebarViewModel(new LoadingPersistence(new List<Playlist> { smart }), library);

        sidebar.LoadPlaylistsAsync().GetAwaiter().GetResult();

        var tile = Assert.Single(sidebar.PlaylistItems);
        Assert.Equal(2, tile.TrackCount);
        Assert.Equal("a.jpg", tile.Art1);
        Assert.Equal("b.jpg", tile.Art2);
        Assert.True(tile.HasCollageArt);
        Assert.False(tile.ShowFallbackIcon);
    }

    /// <summary>Settings is a sheet over the page: a language picked there left the top bar's
    /// Sort label (mirrored from SortLabel) in the old language until the next visit.</summary>
    [AvaloniaFact]
    public void SortLabel_FollowsALanguageSwitch()
    {
        var f = new Fixture(new Playlist { Name = "A" });
        f.Page.SetSortCommand.Execute("tracks");
        var english = f.Page.SortLabel;
        var raised = new List<string?>();
        f.Page.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        try
        {
            Loc.Instance.SetCulture("de");
            Assert.Contains(nameof(LibraryPlaylistsViewModel.SortLabel), raised);
            Assert.NotEqual(english, f.Page.SortLabel);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
        }
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    /// <summary>Back on the page after it got shorter (playlists deleted, or a narrower window:
    /// the square tiles shrink): the saved scroll offset is past the end. The page hides itself
    /// until the restore lands and only gave up after 10 layout passes, but a settled page has
    /// no more passes, so it stayed invisible (a blank page) until something re-laid it out.</summary>
    [AvaloniaFact]
    public void ScrollRestore_PastTheEnd_StillShowsThePage()
    {
        EnsureAppStyles();
        var f = new Fixture(Enumerable.Range(0, 7).Select(i => new Playlist { Name = $"P{i}" }).ToArray());
        f.Page.SavedScrollOffset = 50_000;
        var view = new LibraryPlaylistsView { DataContext = f.Page };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }

        Assert.Equal(1, view.Opacity);
        var sv = view.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.Equal(Math.Max(0, sv.Extent.Height - sv.Viewport.Height), sv.Offset.Y, 1);
        window.Close();
    }

    [AvaloniaFact]
    public void ScrollRestore_WithinTheGrid_LandsOnTheSavedOffset()
    {
        EnsureAppStyles();
        var f = new Fixture(Enumerable.Range(0, 60).Select(i => new Playlist { Name = $"P{i}" }).ToArray());
        f.Page.SavedScrollOffset = 900;
        var view = new LibraryPlaylistsView { DataContext = f.Page };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }

        Assert.Equal(1, view.Opacity);
        Assert.Equal(900, view.GetVisualDescendants().OfType<ScrollViewer>().First().Offset.Y, 1);
        window.Close();
    }
}
