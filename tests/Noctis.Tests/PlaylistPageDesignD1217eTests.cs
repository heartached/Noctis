using System.ComponentModel;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The playlist page, design D with the cover wall (owner 12-17e, "yes I love the design"): the
/// view-model side. Which artwork the header shows, the page's Filter field, pages of 50 and the
/// pinned row's facts.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class PlaylistPageDesignD1217eTests
{
    public PlaylistPageDesignD1217eTests() => ArtistCredit.ResetToDefaults();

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
        Pump();
    }

    /// <summary><paramref name="count"/> songs; song i is on album i / <paramref name="perAlbum"/>,
    /// whose cover is "cover{album}.png" (none with <paramref name="covers"/> false).</summary>
    internal static List<Track> Songs(int count, int perAlbum = 1, bool covers = true, string prefix = "s")
        => Enumerable.Range(0, count).Select(i => new Track
        {
            Id = Guid.NewGuid(), Title = $"{prefix}{i:000}", Artist = $"Artist {i % 3}", AlbumArtist = $"Artist {i % 3}",
            Album = $"Album {i / perAlbum:000}", AlbumId = new Guid(i / perAlbum + 1, 0, 0, new byte[8]),
            AlbumArtworkPath = covers ? $"C:/covers/cover{i / perAlbum}.png" : null,
            Duration = TimeSpan.FromSeconds(180 + i), FilePath = $"C:/m/{prefix}{i:000}.mp3", FileSize = 1_000_000,
        }).ToList();

    internal sealed record Fixture(PlaylistViewModel Vm, Playlist Playlist, FakeLibraryService Library, SidebarViewModel Sidebar);

    internal static async Task<Fixture> Make(IReadOnlyList<Track> tracks, string? customCover = null, bool smart = false)
    {
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(tracks);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var pl = new Playlist { Id = Guid.NewGuid(), Name = "Road", TrackIds = tracks.Select(t => t.Id).ToList(), CoverArtPath = customCover };
        sidebar.Playlists.Add(pl);
        var vm = new PlaylistViewModel(pl, player, lib, persistence, sidebar);
        await PumpUntil(() => vm.Tracks.Count == tracks.Count);
        return new Fixture(vm, pl, lib, sidebar);
    }

    // ── The header's artwork ──

    [Fact]
    public void HeaderArt_CustomCoverOrOneAlbumIsOnePicture_TwoOrMoreAreTheWall_NoneIsPlain()
    {
        Assert.Equal(PlaylistHeaderArt.One, PlaylistViewModel.HeaderArtFor("C:/mine.png", 0));
        Assert.Equal(PlaylistHeaderArt.One, PlaylistViewModel.HeaderArtFor("C:/mine.png", 12));
        Assert.Equal(PlaylistHeaderArt.None, PlaylistViewModel.HeaderArtFor(null, 0));
        Assert.Equal(PlaylistHeaderArt.One, PlaylistViewModel.HeaderArtFor(null, 1));
        Assert.Equal(PlaylistHeaderArt.Many, PlaylistViewModel.HeaderArtFor("", 2));
    }

    [AvaloniaFact]
    public async Task HeaderCovers_AreTheAlbums_InPlaylistOrder_EachOnce_AtMost24()
    {
        var songs = Songs(60, perAlbum: 2);
        songs.Reverse(); // playlist order: album 29 first
        var f = await Make(songs);
        Assert.Equal(PlaylistHeaderArt.Many, f.Vm.HeaderArt);
        Assert.True(f.Vm.IsHeaderMany);
        Assert.Null(f.Vm.HeaderPicturePath);
        Assert.Equal(PlaylistViewModel.HeaderCoverCount, f.Vm.HeaderCovers.Count);
        Assert.Equal("C:/covers/cover29.png", f.Vm.HeaderCovers[0]);
        Assert.Equal("C:/covers/cover28.png", f.Vm.HeaderCovers[1]);
        Assert.Equal(f.Vm.HeaderCovers.Count, f.Vm.HeaderCovers.Distinct().Count());

        // A sort or a filter shows other rows; the covers (and so the wall) stay as they are.
        var raised = new List<string?>();
        f.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        var covers = f.Vm.HeaderCovers;
        f.Vm.SetSortCommand.Execute("Title");
        await PumpUntil(() => f.Vm.Tracks[0].Title == "s000");
        f.Vm.ApplyFilter("s05");
        await PumpUntil(() => f.Vm.Tracks.Count < 60);
        Assert.DoesNotContain(nameof(PlaylistViewModel.HeaderCovers), raised);
        Assert.Same(covers, f.Vm.HeaderCovers);
    }

    [AvaloniaFact]
    public async Task OneAlbum_OrAPictureOfYourOwn_IsOnePicture_NoCoverIsPlain()
    {
        var one = await Make(Songs(5, perAlbum: 5));
        Assert.Equal(PlaylistHeaderArt.One, one.Vm.HeaderArt);
        Assert.Equal("C:/covers/cover0.png", one.Vm.HeaderPicturePath);
        Assert.Empty(one.Vm.HeaderCovers);

        var own = await Make(Songs(8), customCover: "C:/mine.png");
        Assert.Equal(PlaylistHeaderArt.One, own.Vm.HeaderArt);
        Assert.Equal("C:/mine.png", own.Vm.HeaderPicturePath);

        var plain = await Make(Songs(4, covers: false));
        Assert.Equal(PlaylistHeaderArt.None, plain.Vm.HeaderArt);
        Assert.True(plain.Vm.IsHeaderNone);
        Assert.Null(plain.Vm.HeaderPicturePath);

        var empty = await Make(Array.Empty<Track>());
        Assert.Equal(PlaylistHeaderArt.None, empty.Vm.HeaderArt);
    }

    [AvaloniaFact]
    public async Task RemovingAnAlbumsLastSong_TakesItsCoverOff_TheWallTurnsToOnePicture()
    {
        var f = await Make(Songs(3, perAlbum: 2)); // album 0: songs 0-1, album 1: song 2
        Assert.Equal(PlaylistHeaderArt.Many, f.Vm.HeaderArt);
        await f.Vm.RemoveRowsAsync([new PlaylistRow(f.Vm.Tracks[2], 0)]);
        Assert.Equal(PlaylistHeaderArt.One, f.Vm.HeaderArt);
        Assert.Equal("C:/covers/cover0.png", f.Vm.HeaderPicturePath);
    }

    // ── The Filter field ──

    [AvaloniaFact]
    public async Task FilterField_IsTheSearchPillsFilter_BothWays()
    {
        var f = await Make(Songs(30));
        f.Vm.FilterText = "s02";
        await PumpUntil(() => f.Vm.Tracks.Count == 10);
        Assert.Equal("s02", f.Vm.SearchText);
        Assert.All(f.Vm.Tracks, t => Assert.StartsWith("s02", t.Title));
        // The header still describes the whole playlist.
        Assert.Equal(30, f.Vm.TrackCount);

        // The search pill (MainWindowViewModel → ISearchable.ApplyFilter) shows in the field.
        var raised = new List<string?>();
        f.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        ((ISearchable)f.Vm).ApplyFilter("s011");
        await PumpUntil(() => f.Vm.Tracks.Count == 1);
        Assert.Equal("s011", f.Vm.FilterText);
        Assert.Contains(nameof(PlaylistViewModel.FilterText), raised);

        f.Vm.FilterText = "";
        await PumpUntil(() => f.Vm.Tracks.Count == 30);
        Assert.True(f.Vm.CanReorder);
    }

    // ── Pages of 50 ──

    [AvaloniaFact]
    public async Task Pages_Of50_NumbersCarryOn_SortAndFilterGoBackToTheFirst()
    {
        var f = await Make(Songs(120));
        var vm = f.Vm;
        Assert.True(vm.HasPages);
        Assert.Equal(3, vm.PageCount);
        Assert.Equal(50, vm.PageTracks.Count);
        Assert.Equal("1–50 of 120", vm.PageText);
        Assert.False(vm.CanShowPreviousPage);
        Assert.False(vm.PreviousPageCommand.CanExecute(null));

        var changed = 0;
        vm.PageChanged += (_, _) => changed++;
        vm.NextPageCommand.Execute(null);
        Assert.Equal(1, changed);
        Assert.Equal(50, vm.PageStart);
        Assert.Equal("s050", vm.PageTracks[0].Title);
        Assert.Equal("51–100 of 120", vm.PageText);
        Assert.Equal(new PlaylistRow(vm.Tracks[50], 0), vm.PageRowAt(0));
        Assert.Equal(0, vm.PageIndexOf(new PlaylistRow(vm.Tracks[50], 0)));
        Assert.Equal(-1, vm.PageIndexOf(new PlaylistRow(vm.Tracks[0], 0)));
        Assert.Equal(50, vm.PageRows().Count);

        vm.NextPageCommand.Execute(null);
        Assert.Equal(20, vm.PageTracks.Count);
        Assert.Equal("101–120 of 120", vm.PageText);
        Assert.False(vm.NextPageCommand.CanExecute(null));

        // A library update that hands the same songs again keeps the page and its rows.
        var resets = 0;
        vm.PageTracks.CollectionChanged += (_, _) => resets++;
        vm.ApplyFilter(string.Empty); // the same songs loaded again, as after a library update
        await PumpFor(200);
        Assert.Equal(2, vm.Page);
        Assert.Equal(0, resets);

        vm.SetSortCommand.Execute("Duration");
        await PumpUntil(() => vm.Page == 0);
        Assert.Equal(0, vm.Page);

        vm.ShowPage(2);
        vm.FilterText = "s1";
        await PumpUntil(() => vm.Tracks.Count == 20);
        Assert.Equal(0, vm.Page);
        Assert.False(vm.HasPages);
    }

    [AvaloniaFact]
    public async Task FiftySongsOrFewer_NoPager()
    {
        var f = await Make(Songs(50));
        Assert.False(f.Vm.HasPages);
        Assert.Equal(50, f.Vm.PageTracks.Count);
        Assert.Equal(1, f.Vm.PageCount);
    }

    [AvaloniaFact]
    public async Task DeletingTheLastPagesSongs_LandsOnTheNewLastPage_UndoKeepsThePage()
    {
        var f = await Make(Songs(102));
        var vm = f.Vm;
        vm.ShowPage(2);
        Assert.Equal(2, vm.PageTracks.Count);
        await vm.RemoveRowsAsync(vm.PageRows());
        Assert.Equal(100, vm.Tracks.Count);
        Assert.Equal(1, vm.Page);
        Assert.Equal("s050", vm.PageTracks[0].Title);

        // Delete on a middle page: the next page's songs move up; the page stays.
        await vm.RemoveRowsAsync([vm.PageRowAt(0)!]);
        Assert.Equal(1, vm.Page);
        Assert.Equal("s051", vm.PageTracks[0].Title);
        Assert.Equal(49, vm.PageTracks.Count);

        Assert.True(await vm.UndoAsync());
        await PumpUntil(() => vm.Tracks.Count == 100);
        Assert.Equal(1, vm.Page);
        Assert.Equal("s050", vm.PageTracks[0].Title);
    }

    [AvaloniaFact]
    public async Task MoveOnPageTwo_WritesTheAbsolutePlace_AndMovesTheRowOnThePage()
    {
        var f = await Make(Songs(80));
        var vm = f.Vm;
        vm.ShowPage(1);
        var moves = 0;
        vm.PageTracks.CollectionChanged += (_, e) => { if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move) moves++; };
        // Row 2 of page two (s052) to row 5 (absolute 52 → 55).
        await vm.MoveTrack(vm.PageStart + 2, vm.PageStart + 5);
        Assert.Equal(1, moves);
        Assert.Equal("s052", vm.PageTracks[5].Title);
        var order = f.Playlist.TrackIds.Select(id => f.Library.GetTrackById(id)!.Title).ToList();
        Assert.Equal(["s053", "s054", "s055", "s052"], order.Skip(52).Take(4));
        Assert.Equal("s051", order[51]);

        // A block of the page's rows (a multi-selection) by its absolute places.
        var map = await vm.MoveRows([vm.PageStart + 0, vm.PageStart + 1], vm.PageStart + 10);
        Assert.NotNull(map);
        Assert.Equal(["s050", "s051"], f.Playlist.TrackIds.Select(id => f.Library.GetTrackById(id)!.Title).Skip(58).Take(2));
    }

    [AvaloniaFact]
    public async Task PinnedFacts_AreTheWholePlaylists_InTheUiLanguage()
    {
        var f = await Make(Songs(3));
        Assert.Equal($"{f.Vm.TrackCountText} · {f.Vm.TotalDuration}", f.Vm.PinnedFacts);
        Assert.StartsWith("3 songs · ", f.Vm.PinnedFacts);
        var raised = new List<string?>();
        f.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        f.Vm.RefreshLocalizedTexts();
        Assert.Contains(nameof(PlaylistViewModel.PinnedFacts), raised);
    }

    [Fact]
    public void PatchPage_ARemoveOrTwo_StepsRowByRow_ABigChange_FillsAnew()
    {
        var songs = Songs(60);
        var page = new System.Collections.ObjectModel.ObservableCollection<Track>(songs.Take(50));
        var events = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        page.CollectionChanged += (_, e) => events.Add(e.Action);
        // Song 3 removed: the page loses it and takes the next page's first song.
        var slice = songs.Take(50 + 1).Where((_, i) => i != 3).ToList();
        Assert.True(PlaylistViewModel.PatchPage(page, slice));
        Assert.Equal(slice, page);
        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Remove, System.Collections.Specialized.NotifyCollectionChangedAction.Add], events);
        // A new sort: every row changes, the page is filled anew instead.
        var sorted = Enumerable.Reverse(songs).Take(50).ToList();
        Assert.False(PlaylistViewModel.PatchPage(page, sorted));
    }

    internal static async Task PumpFor(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until) { Pump(1); await Task.Delay(5); }
    }
}
