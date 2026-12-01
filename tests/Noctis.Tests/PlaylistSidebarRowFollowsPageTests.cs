using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01: songs removed or reordered on the playlist page left the playlist's sidebar row (and
/// its Playlists tile, the same item) as it was: "3 tracks" after one was removed, and the cover
/// collage of the old first albums, until the next library change or restart. Adding songs
/// (SidebarViewModel.AddTracksToPlaylistsAsync) already rebuilt the row.
/// </summary>
public class PlaylistSidebarRowFollowsPageTests
{
    private sealed class Store : TestPersistenceService
    {
        public Playlist Playlist { get; } = new() { Id = Guid.NewGuid(), Name = "Gym" };
        public override Task<List<Playlist>> LoadPlaylistsAsync() => Task.FromResult(new List<Playlist> { Playlist });
        public override Task SavePlaylistsAsync(List<Playlist> playlists) => Task.CompletedTask;
    }

    private static Track T(string title) => new()
    {
        Id = Guid.NewGuid(), Title = title, Album = "Album " + title, AlbumId = Guid.NewGuid(),
        AlbumArtworkPath = $"C:/art/{title}.jpg", Duration = TimeSpan.FromMinutes(1),
    };

    private static async Task<(SidebarViewModel Sidebar, PlaylistViewModel Page, PlaylistNavItem Row, Track[] Songs)> Setup()
    {
        var songs = new[] { T("a"), T("b"), T("c") };
        var store = new Store();
        store.Playlist.TrackIds.AddRange(songs.Select(s => s.Id));
        var library = new FakeLibraryService();
        library.TrackList.AddRange(songs);
        var sidebar = new SidebarViewModel(store, library);
        await sidebar.LoadPlaylistsAsync();
        var player = new PlayerViewModel(new FakeAudioPlayer(), library, store, new FakeAnimatedCoverService());
        var page = new PlaylistViewModel(store.Playlist, player, library, store, sidebar);
        for (var i = 0; i < 200 && page.Tracks.Count < 3; i++) await Task.Delay(10);
        var row = sidebar.PlaylistItems.Single(r => r.PlaylistId == store.Playlist.Id);
        return (sidebar, page, row, songs);
    }

    [AvaloniaFact]
    public async Task RemovingASong_UpdatesTheSidebarRowCount()
    {
        var (_, page, row, songs) = await Setup();
        Assert.Equal(3, row.TrackCount);

        await page.RemoveTrackCommand.ExecuteAsync(songs[1]);

        Assert.Equal(2, page.TrackCount);
        Assert.Equal(2, row.TrackCount);
        Assert.StartsWith("2 tracks", row.MetaText);
    }

    [AvaloniaFact]
    public async Task ReorderingSongs_UpdatesTheCoverCollage_OnTheRowAndThePage()
    {
        var (_, page, row, songs) = await Setup();
        Assert.Equal(songs[0].AlbumArtworkPath, row.Art1);
        var changed = new List<string?>();
        page.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await page.MoveTrack(0, 2); // a, b, c -> b, c, a

        Assert.Equal(songs[1].AlbumArtworkPath, row.Art1);
        Assert.Equal(songs[1].AlbumArtworkPath, page.Art1);
        Assert.Contains(nameof(PlaylistViewModel.Art1), changed);
    }

    /// <summary>12-01 live check: after a remove or a drag the header still read "Updated Nov 1"
    /// (the save had moved ModifiedAt to today) until the page was opened again.</summary>
    [AvaloniaTheory]
    [InlineData("remove")]
    [InlineData("move")]
    public async Task RemovingOrReordering_UpdatesTheHeadersUpdatedDate(string action)
    {
        var (_, page, _, songs) = await Setup();
        var changed = new List<string?>();
        page.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        if (action == "remove") await page.RemoveTrackCommand.ExecuteAsync(songs[1]);
        else await page.MoveTrack(0, 2);

        Assert.Contains(nameof(PlaylistViewModel.ModifiedDateDisplay), changed);
    }
}
