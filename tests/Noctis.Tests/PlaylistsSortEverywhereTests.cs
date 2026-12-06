using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using Avalonia.Headless.XUnit;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #285 (drewski-00h): "the playlists can't be sorted" in the Add to Playlist picker,
/// and the order "might affect the Home screen's Playlist order as well" (the sidebar). One
/// remembered order (the Playlists page's Sort choices) for the page, the dialog and the
/// sidebar; Default keeps everyone's list as it is. The dialog re-sorts in place, ticks kept.
/// </summary>
[Collection("Localization")]
public class PlaylistsSortEverywhereTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A sidebar holding <paramref name="specs"/> in that (the user's own) order.</summary>
    private static SidebarViewModel Sidebar(params (string Name, int Days, int Tracks, string Folder, bool Pinned)[] specs)
    {
        var sidebar = new SidebarViewModel(new TestPersistenceService(), new FakeLibraryService());
        foreach (var (name, days, tracks, folder, pinned) in specs)
        {
            var pl = new Playlist { Name = name, CreatedAt = T0.AddDays(days), ModifiedAt = T0.AddDays(-days), Folder = folder, IsPinned = pinned };
            sidebar.Playlists.Add(pl);
            sidebar.PlaylistItems.Add(new PlaylistNavItem
            {
                Key = $"playlist:{pl.Id}", Label = name, PlaylistId = pl.Id, TrackCount = tracks,
                Folder = folder, IsPinned = pinned, MetaText = $"{tracks} tracks",
            });
        }
        sidebar.RebuildSidebarRows();
        return sidebar;
    }

    private static (string, int, int, string, bool) L(string name, int days = 0, int tracks = 0) => (name, days, tracks, "", false);

    private static List<string> Labels(IEnumerable<PlaylistNavItem> rows) => rows.Select(r => r.Label).ToList();
    private static List<string> Labels(IEnumerable<AddToPlaylistRow> rows) => rows.Select(r => r.Playlist.Label).ToList();

    private static Track Song() => new() { Id = Guid.NewGuid(), Title = "Song", FilePath = "song.mp3" };

    private static void InEnglish(Action body)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try { body(); }
        finally { CultureInfo.CurrentCulture = before; }
    }

    // ── Add to Playlist dialog ──────────────────────────────────────────

    [Fact]
    public void Dialog_Default_IsTodaysOrder() => InEnglish(() =>
    {
        var sidebar = Sidebar(L("Warehouse"), L("Ambient"), L("Techno, Hard"), L("Opener"));
        var vm = sidebar.CreateAddToPlaylistViewModel(new[] { Song() });

        Assert.Equal("default", vm.SortMode);
        Assert.False(vm.IsSortActive);
        Assert.Equal(new[] { "Warehouse", "Ambient", "Techno, Hard", "Opener" }, Labels(vm.Rows));
    });

    [Theory]
    [InlineData("name", new[] { "Ambient", "Mix 2", "mix 10", "Opener", "Warehouse" })]
    [InlineData("created", new[] { "Opener", "mix 10", "Ambient", "Mix 2", "Warehouse" })]
    [InlineData("modified", new[] { "Warehouse", "Mix 2", "Ambient", "mix 10", "Opener" })]
    [InlineData("tracks", new[] { "mix 10", "Ambient", "Warehouse", "Mix 2", "Opener" })]
    [InlineData("default", new[] { "Warehouse", "Mix 2", "Ambient", "mix 10", "Opener" })]
    public void Dialog_EachOrder(string mode, string[] expected) => InEnglish(() =>
    {
        var sidebar = Sidebar(L("Warehouse", 0, 5), L("Mix 2", 1, 3), L("Ambient", 2, 9), L("mix 10", 3, 12), L("Opener", 4, 0));
        var vm = sidebar.CreateAddToPlaylistViewModel(new[] { Song() });

        vm.SetSortCommand.Execute(mode);

        Assert.Equal(expected, Labels(vm.Rows));
        Assert.Equal(mode != "default", vm.IsSortActive);
    });

    [Fact]
    public void Dialog_ReSort_MovesTheSameRows_TicksStay_AndAddKeepsWorking() => InEnglish(() =>
    {
        var sidebar = Sidebar(L("Warehouse"), L("Ambient"), L("Techno"), L("Opener"));
        var vm = sidebar.CreateAddToPlaylistViewModel(new[] { Song() });
        var rows = vm.Rows.ToList();
        vm.ToggleRowCommand.Execute(rows[0]); // Warehouse
        vm.ToggleRowCommand.Execute(rows[2]); // Techno
        var actions = new List<NotifyCollectionChangedAction>();
        vm.Rows.CollectionChanged += (_, e) => actions.Add(e.Action);

        vm.SetSortCommand.Execute("name");

        // Moved in place: no reset (every row rebuilt) and no row replaced.
        Assert.All(actions, a => Assert.Equal(NotifyCollectionChangedAction.Move, a));
        Assert.Equal(rows.ToHashSet(), vm.Rows.ToHashSet());
        Assert.Equal(new[] { "Ambient", "Opener", "Techno", "Warehouse" }, Labels(vm.Rows));
        Assert.Equal(2, vm.CheckedCount);
        Assert.True(rows[0].IsChecked && rows[2].IsChecked);

        IReadOnlyList<PlaylistNavItem>? picked = null;
        vm.PlaylistsSelected += (_, p) => picked = p;
        vm.AddCheckedCommand.Execute(null);
        Assert.Equal(new[] { "Techno", "Warehouse" }, picked!.Select(p => p.Label)); // list order
    });

    [Fact]
    public void Dialog_AlreadyOnMarks_FollowTheirRows() => InEnglish(() =>
    {
        var song = Song();
        var sidebar = Sidebar(L("Zed"), L("Alpha"));
        sidebar.Playlists[0].TrackIds.Add(song.Id); // Zed holds it
        var vm = sidebar.CreateAddToPlaylistViewModel(new[] { song });

        vm.SetSortCommand.Execute("name");

        Assert.Equal(new[] { "Alpha", "Zed" }, Labels(vm.Rows));
        Assert.False(vm.Rows[0].IsAlreadyOnPlaylist);
        Assert.True(vm.Rows[1].IsAlreadyOnPlaylist);
    });

    [Fact]
    public void Dialog_Choice_IsRemembered_ForTheNextDialog_TheSidebarAndThePage() => InEnglish(() =>
    {
        var sidebar = Sidebar(L("Warehouse"), L("Ambient"), L("Opener"));
        var library = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), library, persistence, new FakeAnimatedCoverService());
        var page = new LibraryPlaylistsViewModel(sidebar, player, library, persistence);
        page.Refresh();

        sidebar.CreateAddToPlaylistViewModel(new[] { Song() }).SetSortCommand.Execute("name");

        Assert.Equal("name", sidebar.PlaylistsSortMode);
        var next = sidebar.CreateAddToPlaylistViewModel(new[] { Song() });
        Assert.Equal("name", next.SortMode);
        Assert.Equal(new[] { "Ambient", "Opener", "Warehouse" }, Labels(next.Rows));
        Assert.Equal(new[] { "Ambient", "Opener", "Warehouse" }, Labels(sidebar.SidebarRows));
        Assert.Equal("name", page.SortMode);
        Assert.Equal(new[] { "Ambient", "Opener", "Warehouse" }, Labels(page.FilteredPlaylists));

        // And back from the page: its Sort menu is the same setting.
        page.SetSortCommand.Execute("default");
        Assert.Equal("default", sidebar.PlaylistsSortMode);
        Assert.Equal(new[] { "Warehouse", "Ambient", "Opener" }, Labels(sidebar.SidebarRows));
    });

    // ── Sidebar ─────────────────────────────────────────────────────────

    [Fact]
    public void Sidebar_SortsInsideItsGroups_PinnedFolderMembersAndTopLevel() => InEnglish(() =>
    {
        var sidebar = Sidebar(
            ("Zulu Pin", 0, 0, "", true), ("Alpha Pin", 0, 0, "", true),
            ("Loose B", 0, 0, "", false),
            ("Yankee", 0, 0, "Mixes", false), ("Bravo", 0, 0, "Mixes", false),
            ("Loose A", 0, 0, "", false));
        var before = Labels(sidebar.SidebarRows);

        sidebar.SetPlaylistsSortCommand.Execute("name");

        // Pinned first (sorted), then folders and loose playlists by name, a folder's playlists sorted inside it.
        Assert.Equal(new[] { "Alpha Pin", "Zulu Pin", "Loose A", "Loose B", "Mixes", "Bravo", "Yankee" }, Labels(sidebar.SidebarRows));
        Assert.True(sidebar.SidebarRows[4].IsFolder);
        Assert.True(sidebar.SidebarRows[5].IsInFolder && sidebar.SidebarRows[6].IsInFolder);

        sidebar.SetPlaylistsSortCommand.Execute("default");
        Assert.Equal(before, Labels(sidebar.SidebarRows));
    });

    [Fact]
    public void Sidebar_FolderTakesItsNewestPlaylistsDate_AndAllItsSongs()
    {
        var sidebar = Sidebar(
            ("Loose Old", 1, 30, "", false),
            ("In Folder New", 9, 4, "Box", false), ("In Folder Old", 0, 4, "Box", false),
            ("Loose Mid", 5, 10, "", false));

        sidebar.SetPlaylistsSortCommand.Execute("created");
        Assert.Equal(new[] { "Box", "In Folder New", "In Folder Old", "Loose Mid", "Loose Old" }, Labels(sidebar.SidebarRows));

        sidebar.SetPlaylistsSortCommand.Execute("tracks"); // Box = 8 songs
        Assert.Equal(new[] { "Loose Old", "Loose Mid", "Box", "In Folder New", "In Folder Old" }, Labels(sidebar.SidebarRows));
    }

    [Fact]
    public void Sidebar_Sorted_ARenameTakesItsNewPlace() => InEnglish(() =>
    {
        var sidebar = Sidebar(L("Bravo"), L("Charlie"));
        sidebar.SetPlaylistsSortCommand.Execute("name");

        sidebar.RenamePlaylist(sidebar.Playlists[1].Id, "Alpha").GetAwaiter().GetResult();

        Assert.Equal(new[] { "Alpha", "Bravo" }, Labels(sidebar.SidebarRows));
    });

    [Fact]
    public void Sidebar_Sorted_ANewTopPlaylist_KeepsTheUsersOwnOrderUnderneath() => InEnglish(() =>
    {
        // New Playlist and Folder Position = Top saves the top-level order (SidebarOrder) from
        // the order shown; with a sort on, that must stay the user's order, not the sorted one.
        var sidebar = Sidebar(L("Zed"), L("Alpha"));
        sidebar.NewPlaylistsAtTop = true;
        sidebar.SetPlaylistsSortCommand.Execute("name");

        sidebar.CreatePlaylistFromTracksAsync("New", Array.Empty<Track>()).GetAwaiter().GetResult();
        Assert.Equal(new[] { "Alpha", "New", "Zed" }, Labels(sidebar.SidebarRows));

        sidebar.SetPlaylistsSortCommand.Execute("default");
        Assert.Equal(new[] { "New", "Zed", "Alpha" }, Labels(sidebar.SidebarRows));
    });

    // ── Remembered across a restart ─────────────────────────────────────

    [AvaloniaFact]
    public async Task Setting_DefaultsToDefault_SurvivesARestart_AndUnknownLoadsAsDefault()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            SettingsViewModel Create() => new(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            var vm = Create();
            await vm.LoadAsync();
            Assert.Equal("default", vm.PlaylistsSortMode);

            vm.PlaylistsSortMode = "modified";
            await vm.SaveAsync();
            var reloaded = Create();
            await reloaded.LoadAsync();
            Assert.Equal("modified", reloaded.PlaylistsSortMode);

            await File.WriteAllTextAsync(Path.Combine(root, "settings.json"), "{ \"playlistsSortMode\": \"bogus\" }");
            var odd = Create();
            await odd.LoadAsync();
            Assert.Equal("default", odd.PlaylistsSortMode);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>Settings › Player's quick playlist pickers list the playlists to pick from too.</summary>
    [AvaloniaFact]
    public async Task QuickPlaylistPickers_FollowTheOrder()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var library = new FakeLibraryService();
            var sidebar = Sidebar(L("Warehouse", 0, 1), L("mix 10", 1, 0), L("Ambient", 2, 0), L("Mix 2", 3, 0));
            var player = new PlayerViewModel(new FakeAudioPlayer(), library, new TestPersistenceService(), new FakeAnimatedCoverService());
            player.SetSidebar(sidebar);
            var vm = new SettingsViewModel(new PersistenceService(root), library, new NoOpPlayHistory());
            await vm.LoadAsync();
            vm.SetPlayer(player);

            vm.RefreshQuickPlaylistOptions();
            Assert.Equal(new[] { "Warehouse", "mix 10", "Ambient", "Mix 2" }, vm.QuickPlaylistOptions.Skip(1).Select(o => o.Label));

            vm.PlaylistsSortMode = "name";
            vm.RefreshQuickPlaylistOptions();
            Assert.Equal(new[] { "Ambient", "Mix 2", "mix 10", "Warehouse" }, vm.QuickPlaylistOptions.Skip(1).Select(o => o.Label));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
