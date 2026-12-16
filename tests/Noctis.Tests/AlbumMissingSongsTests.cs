using Avalonia.Controls;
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
/// Discord 12-15 (Otter): the album page shows, under the songs of a partly owned album, a folded
/// "N more songs on this album" line with the songs the library lacks, each with Add to Wishlist.
/// They are not tracks: play, shuffle, the song count and the queue never see them. Settings ›
/// Album page switches it off (Duckyvictus); off, or with Deezer off, nothing is fetched.
/// </summary>
public class AlbumMissingSongsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public AlbumMissingSongsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private sealed record Page(AlbumDetailViewModel Vm, PlayerViewModel Player, Album Album, SettingsViewModel Settings,
        AlbumTracklistServiceTests.DeezerFake Deezer, WishlistService Wishlist, FakeLibraryService Library);

    private static Track Song(Guid albumId, string title, int number, int seconds, int total = 14, bool compilation = false) => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        Artist = "The Weeknd",
        AlbumArtist = "The Weeknd",
        Album = "After Hours",
        AlbumId = albumId,
        TrackNumber = number,
        TrackCount = total,
        DiscNumber = 1,
        IsCompilation = compilation,
        FilePath = TestPaths.Primary("Music", "After Hours", $"{number:00}.mp3"),
        Duration = TimeSpan.FromSeconds(seconds),
    };

    private Page Open(bool settingOn = true, bool deezerOn = true, bool compilation = false, string albumName = "After Hours")
    {
        var lib = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var albumId = Guid.NewGuid();
        var songs = new List<Track>
        {
            Song(albumId, "Alone Again", 1, 251, compilation: compilation),
            Song(albumId, "Too Late", 2, 240, compilation: compilation),
            Song(albumId, "Blinding Lights", 9, 200, compilation: compilation),
        };
        lib.TrackList.AddRange(songs);
        lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = "The Weeknd" });
        var album = new Album { Id = albumId, Name = albumName, Artist = "The Weeknd", Tracks = songs, TrackCount = songs.Count };
        ((List<Album>)lib.Albums).Add(album);
        var settings = new SettingsViewModel(new PersistenceService(Path.Combine(_root, Guid.NewGuid().ToString("N"))), new FakeLibraryService(), new NoOpPlayHistoryService())
        {
            AlbumShowMissingSongs = settingOn,
            DeezerEnabled = deezerOn,
        };
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var vm = new AlbumDetailViewModel(album, player, persistence, lib, new SidebarViewModel(persistence, lib),
            new RebuildKeepsScroll223Tests.NoLastFm(), settings);
        var deezer = new AlbumTracklistServiceTests.DeezerFake();
        var wishlist = new WishlistService(Path.Combine(_root, Guid.NewGuid().ToString("N"), "wishlist.json"));
        vm.AttachMissingSongs(AlbumTracklistServiceTests.Create(deezer, persistence), wishlist);
        return new Page(vm, player, album, settings, deezer, wishlist, lib);
    }

    private static async Task Settle(AlbumDetailViewModel vm)
    {
        Dispatcher.UIThread.RunJobs();
        await vm.MissingSongsTask;
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task PartlyOwnedAlbum_ShowsAFoldedLine_WithTheOtherSongsInAlbumOrder()
    {
        var p = Open();
        Assert.False(p.Vm.HasMissingSongs); // nothing before the page has painted
        await Settle(p.Vm);

        Assert.True(p.Vm.HasMissingSongs);
        Assert.False(p.Vm.IsMissingSongsExpanded);
        Assert.Equal("11 more songs on this album", p.Vm.MissingSongsHeader);
        Assert.Equal(new[] { 3, 4, 5, 6, 7, 8, 10, 11, 12, 13, 14 }, p.Vm.MissingSongs.Select(r => r.Number));
        Assert.Equal("Hardest To Love", p.Vm.MissingSongs[0].Title);
        Assert.Equal("3:31", p.Vm.MissingSongs[0].DurationText);

        p.Vm.ToggleMissingSongsCommand.Execute(null);
        Assert.True(p.Vm.IsMissingSongsExpanded);
    }

    [AvaloniaFact]
    public async Task TheMissingSongsAreNotTracks_PlayCountsAndQueueStayTheOwnedOnes()
    {
        var p = Open();
        await Settle(p.Vm);
        Assert.Equal(11, p.Vm.MissingSongs.Count);

        Assert.Equal(3, p.Vm.Tracks.Count);
        Assert.Equal(3, p.Vm.DiscGroups.Sum(g => g.Tracks.Count));
        Assert.Equal(3, p.Album.TrackCount);

        p.Vm.PlayAllCommand.Execute(null);
        var queued = new List<Track> { p.Player.CurrentTrack! };
        queued.AddRange(p.Player.UpNext);
        Assert.Equal(3, queued.Count);
        Assert.All(queued, t => Assert.Contains(t, p.Album.Tracks));
    }

    [AvaloniaFact]
    public async Task SettingOff_NothingFetched_NothingShown_OnAgainShowsIt()
    {
        var p = Open(settingOn: false);
        await Settle(p.Vm);
        Assert.Empty(p.Deezer.Urls);
        Assert.False(p.Vm.HasMissingSongs);

        p.Settings.AlbumShowMissingSongs = true;
        await Settle(p.Vm);
        Assert.True(p.Vm.HasMissingSongs);

        p.Settings.AlbumShowMissingSongs = false;
        await Settle(p.Vm);
        Assert.False(p.Vm.HasMissingSongs);
    }

    [AvaloniaFact]
    public async Task DeezerOff_NothingFetched()
    {
        var p = Open(deezerOn: false);
        await Settle(p.Vm);
        Assert.Empty(p.Deezer.Urls);
        Assert.False(p.Vm.HasMissingSongs);
    }

    [AvaloniaFact]
    public async Task ACompilation_IsNeverLookedUp()
    {
        var p = Open(compilation: true);
        await Settle(p.Vm);
        Assert.Empty(p.Deezer.Urls);
        Assert.False(p.Vm.HasMissingSongs);
        Assert.Equal(AlbumGapMatcher.Verdict.Compilation, p.Vm.MissingSongsVerdict);
    }

    [AvaloniaFact]
    public async Task Offline_ShowsNothing()
    {
        var p = Open();
        p.Deezer.Offline = true;
        await Settle(p.Vm);
        Assert.NotEmpty(p.Deezer.Urls);
        Assert.False(p.Vm.HasMissingSongs);
    }

    [AvaloniaFact]
    public async Task AddedSongs_LeaveTheList_WithoutAnotherRequest()
    {
        var p = Open();
        await Settle(p.Vm);
        p.Deezer.Urls.Clear();

        p.Album.Tracks.Add(Song(p.Album.Id, "Hardest To Love", 3, 211));
        p.Library.RaiseLibraryUpdated();
        await Settle(p.Vm);

        Assert.Equal(10, p.Vm.MissingSongs.Count);
        Assert.DoesNotContain(p.Vm.MissingSongs, r => r.Title == "Hardest To Love");
        Assert.Empty(p.Deezer.Urls); // the cache answered
    }

    [AvaloniaFact]
    public async Task Wishlist_PerSongAndAll_KeptApartFromTheAlbumOfTheSameName()
    {
        var p = Open();
        await Settle(p.Vm);
        var title = p.Vm.MissingSongs.Single(r => r.Title == "After Hours"); // the title track

        p.Vm.ToggleMissingSongWishlistCommand.Execute(title);
        Assert.True(title.IsWishlisted);
        var entry = Assert.Single(p.Wishlist.Items);
        Assert.Equal("song", entry.Kind);
        Assert.Equal("After Hours", entry.Title);
        Assert.Equal("After Hours", entry.Album);
        Assert.Equal("The Weeknd", entry.Artist);
        Assert.Equal("The Weeknd - After Hours", entry.CopyText);
        // The album "After Hours" is not on the Wishlist: the song is.
        Assert.False(p.Wishlist.Contains("The Weeknd", "After Hours"));

        Assert.True(p.Vm.CanAddAllMissingSongs);
        p.Vm.AddAllMissingSongsToWishlistCommand.Execute(null);
        Assert.Equal(11, p.Wishlist.Count);
        Assert.All(p.Vm.MissingSongs, r => Assert.True(r.IsWishlisted));
        Assert.False(p.Vm.CanAddAllMissingSongs);

        p.Vm.ToggleMissingSongWishlistCommand.Execute(title);
        Assert.False(title.IsWishlisted);
        Assert.Equal(10, p.Wishlist.Count);
    }

    [AvaloniaFact]
    public async Task View_FoldedLine_ThenDimRows_NotInTheTrackList()
    {
        var p = Open();
        var view = new AlbumDetailView { DataContext = p.Vm };
        var window = new Window { Width = 1100, Height = 900, Content = view };
        window.Show();
        await Settle(p.Vm);
        Dispatcher.UIThread.RunJobs();

        var section = view.FindControl<StackPanel>("MissingSongsSection")!;
        Assert.True(section.IsVisible);
        var toggle = view.FindControl<Button>("MissingSongsToggle")!;
        Assert.Equal("11 more songs on this album", Avalonia.Automation.AutomationProperties.GetName(toggle));

        p.Vm.ToggleMissingSongsCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        var list = view.FindControl<ItemsControl>("MissingSongsList")!;
        Assert.Equal(11, list.ItemCount);
        // The song list's ListBoxes hold the three owned songs only.
        var rows = view.GetVisualDescendants().OfType<ListBox>().Sum(l => l.ItemCount);
        Assert.Equal(3, rows);
        window.Close();
    }
    // ── The setting ──

    [Fact]
    public void Setting_OnForANewInstall_AndForAFileFromBefore()
    {
        Assert.True(new AppSettings().AlbumShowMissingSongs);
        var s = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("""{ "volume": 42 }""")!;
        Assert.True(s.AlbumShowMissingSongs);
    }

    [AvaloniaFact]
    public async Task Setting_Off_SurvivesSaveAndReload_AndResetTurnsItBackOn()
    {
        var dir = Path.Combine(_root, "settings");
        var vm = new SettingsViewModel(new PersistenceService(dir), new FakeLibraryService(), new NoOpPlayHistoryService());
        await vm.LoadAsync();
        Assert.True(vm.AlbumShowMissingSongs);
        vm.AlbumShowMissingSongs = false;
        await vm.SaveAsync();

        var reloaded = new SettingsViewModel(new PersistenceService(dir), new FakeLibraryService(), new NoOpPlayHistoryService());
        await reloaded.LoadAsync();
        Assert.False(reloaded.AlbumShowMissingSongs);
        Assert.False(reloaded.GetSettings().AlbumShowMissingSongs);

        reloaded.ResetSettingsToDefaults(reloaded.CreateResetSettings());
        Assert.True(reloaded.AlbumShowMissingSongs);
    }

    // ── Wishlist: songs kept apart from releases ──

    [Fact]
    public void Wishlist_ASongAndAReleaseOfOneName_AreTwoEntries_AndSurviveAReload()
    {
        var path = Path.Combine(_root, "wl", "wishlist.json");
        var w = new WishlistService(path);
        Assert.True(w.Add(new WishlistItem { Kind = "song", Artist = "The Weeknd", Title = "After Hours", Album = "After Hours" }));
        Assert.False(w.Add(new WishlistItem { Kind = "song", Artist = "the weeknd", Title = "after hours", Album = "AFTER HOURS" }));
        Assert.True(w.Add(new WishlistItem { Kind = "song", Artist = "The Weeknd", Title = "After Hours", Album = "Live At SoFi Stadium" }));
        Assert.True(w.Add(new WishlistItem { Kind = "album", Artist = "The Weeknd", Title = "After Hours" }));
        Assert.Equal(3, w.Count);

        var again = new WishlistService(path);
        Assert.Equal(3, again.Count);
        Assert.True(again.Contains("The Weeknd", "After Hours"));
        Assert.True(again.ContainsSong("The Weeknd", "After Hours", "After Hours"));
        Assert.False(again.ContainsSong("The Weeknd", "After Hours", "Starboy"));

        Assert.True(again.Remove("The Weeknd", "After Hours")); // the album only
        Assert.True(again.ContainsSong("The Weeknd", "After Hours", "After Hours"));
        Assert.True(again.Remove(again.Items.First(i => i.Album == "Live At SoFi Stadium")));
        Assert.Single(again.Items);
    }
}
