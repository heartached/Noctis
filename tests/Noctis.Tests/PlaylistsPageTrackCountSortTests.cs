using Noctis.Models;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Playlists page › Sort › Track count ordered by the stored id list (Playlist.TrackIds.Count)
/// while every tile shows the songs the library resolves (PlaylistNavItem.TrackCount): a smart
/// playlist keeps no ids, so a "25 tracks" smart tile sorted below "1 track", and a playlist with
/// songs under a hidden folder sorted by songs it does not show.
/// </summary>
public class PlaylistsPageTrackCountSortTests
{
    [Fact]
    public void TrackCountSort_FollowsTheCountTheTilesShow()
    {
        var library = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var sidebar = new SidebarViewModel(persistence, library);
        var player = new PlayerViewModel(new FakeAudioPlayer(), library, persistence, new FakeAnimatedCoverService());
        var vm = new LibraryPlaylistsViewModel(sidebar, player, library, persistence);

        // Smart: no stored ids, 25 shown. Hidden: 9 stored ids, 2 shown. Plain: 5 and 5.
        var smart = new Playlist { Name = "Smart", IsSmartPlaylist = true };
        var hidden = new Playlist { Name = "Hidden" };
        for (var i = 0; i < 9; i++) hidden.TrackIds.Add(Guid.NewGuid());
        var plain = new Playlist { Name = "Plain" };
        for (var i = 0; i < 5; i++) plain.TrackIds.Add(Guid.NewGuid());
        foreach (var (pl, shown) in new[] { (hidden, 2), (plain, 5), (smart, 25) })
        {
            sidebar.Playlists.Add(pl);
            sidebar.PlaylistItems.Add(new PlaylistNavItem
            {
                Key = $"playlist:{pl.Id}", Label = pl.Name, PlaylistId = pl.Id,
                IsSmartPlaylist = pl.IsSmartPlaylist, TrackCount = shown,
            });
        }

        vm.SetSortCommand.Execute("tracks");

        Assert.Equal(new[] { "Smart", "Plain", "Hidden" }, vm.FilteredPlaylists.Select(p => p.Label));
    }
}
