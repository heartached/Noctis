using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #277: the artist page's Not in Library tab. Nothing is asked of Deezer until the tab is
/// opened; it loads once (the list is cached, a second open asks nothing); a library change
/// compares again from the list already loaded; the tiles add to and remove from the Wishlist and
/// follow it; a left page stops its work.
/// </summary>
public class ArtistDiscographyTabTests : IDisposable
{
    private readonly TestPersistenceService _persistence = new();
    private readonly string _wishlistFile;
    private readonly ITestOutputHelper _o;

    public ArtistDiscographyTabTests(ITestOutputHelper o)
    {
        _o = o;
        _wishlistFile = Path.Combine(_persistence.DataDirectory, "wishlist.json");
    }

    public void Dispose() => _persistence.Dispose();

    /// <summary>Deezer for "Nova": a search, then one page of four releases.</summary>
    private sealed class Deezer : HttpMessageHandler
    {
        public int Requests;
        public int Covers;
        public int AlbumPages;
        public bool Offline;
        public string Page = """
        {"data":[
          {"id":11,"title":"First Light (Deluxe Edition)","record_type":"album","release_date":"2019-03-01","cover_medium":"https://cdn-images.dzcdn.net/images/cover/11/250x250.jpg"},
          {"id":12,"title":"Second Wave","record_type":"album","release_date":"2022-06-10","cover_medium":"https://cdn-images.dzcdn.net/images/cover/12/250x250.jpg"},
          {"id":13,"title":"Glow","record_type":"single","release_date":"2023-01-20","cover_medium":"https://cdn-images.dzcdn.net/images/cover/13/250x250.jpg"},
          {"id":14,"title":"Afterglow","record_type":"ep","release_date":"2024-05-05","cover_medium":"https://cdn-images.dzcdn.net/images/cover/14/250x250.jpg"}
        ],"total":4}
        """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith("https://cdn-images.dzcdn.net/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Covers);
                var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0xFF, 0xD9 };
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) });
            }
            Interlocked.Increment(ref Requests);
            if (url.Contains("/albums?", StringComparison.Ordinal)) Interlocked.Increment(ref AlbumPages);
            if (Offline) throw new HttpRequestException("offline");
            var json = url.StartsWith("https://api.deezer.com/search/artist", StringComparison.Ordinal)
                ? """{"data":[{"id":7,"name":"Nova","nb_fan":5000}]}"""
                : url.StartsWith("https://api.deezer.com/artist/7/albums", StringComparison.Ordinal) ? Page : "{}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private static Album MakeAlbum(string name, string artist, params string[] songs)
    {
        var id = Guid.NewGuid();
        var album = new Album { Id = id, Name = name, Artist = artist, Year = 2019, Tracks = new List<Track>() };
        var n = 1;
        foreach (var s in songs)
            album.Tracks.Add(new Track
            {
                Id = Guid.NewGuid(), Title = s, Artist = artist, AlbumArtist = artist, Album = name, AlbumId = id,
                TrackNumber = n++, DiscNumber = 1, Year = 2019, Duration = TimeSpan.FromMinutes(3),
            });
        album.TrackCount = 10; // an album, whatever the files present
        return album;
    }

    private (ArtistDetailViewModel Vm, FakeLibraryService Lib, PlayerViewModel Player) Make(
        Deezer deezer, string artist = "Nova", bool withWishlist = true, ArtistDiscographyService? service = null)
    {
        var lib = new FakeLibraryService();
        var album = MakeAlbum("First Light", artist, "Dawn", "Noon");
        ((List<Album>)lib.Albums).Add(album);
        lib.TrackList.AddRange(album.Tracks);
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        service ??= new ArtistDiscographyService(new HttpClient(deezer), _persistence);
        var wishlist = withWishlist ? new WishlistService(_wishlistFile) : null;
        var vm = new ArtistDetailViewModel(artist, lib, player, discography: service, wishlist: wishlist);
        return (vm, lib, player);
    }

    internal static void PumpUntil(Func<bool> done, double seconds = 10)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static string[] Titles(IEnumerable<MissingReleaseRow> rows) => rows.Select(r => r.Title).ToArray();

    [AvaloniaFact]
    public void NothingIsAsked_UntilTheTabOpens_ThenOnce()
    {
        var deezer = new Deezer();
        var (vm, _, _) = Make(deezer);
        Assert.True(vm.ShowMissingTab);
        vm.SelectTabCommand.Execute("albums");
        vm.SelectTabCommand.Execute("similar");
        PumpUntil(() => false, 0.3);
        Assert.Equal(0, deezer.Requests);
        Assert.Equal(ArtistDetailViewModel.MissingStatus.None, vm.MissingState);

        vm.SelectTabCommand.Execute("missing");
        Assert.True(vm.IsTabMissing);
        Assert.Equal(ArtistDetailViewModel.MissingStatus.Loading, vm.MissingState);
        PumpUntil(() => vm.MissingAlbums.Count + vm.MissingSingles.Count == 3);

        // "First Light (Deluxe Edition)" is the album the library has.
        Assert.Equal(new[] { "Second Wave" }, Titles(vm.MissingAlbums));
        Assert.Equal(new[] { "Afterglow", "Glow" }, Titles(vm.MissingSingles)); // newest first
        Assert.Equal(ArtistDetailViewModel.MissingStatus.None, vm.MissingState);
        Assert.True(vm.HasMissingAlbums);
        Assert.Equal(2, vm.MissingSingleCount);
        Assert.Equal(2, deezer.Requests); // search + one page

        // The covers of the shown tiles, once each.
        PumpUntil(() => vm.MissingAlbums.Concat(vm.MissingSingles).All(r => r.HasCover));
        Assert.Equal(3, deezer.Covers);
        Assert.All(vm.MissingAlbums.Concat(vm.MissingSingles), r => Assert.True(File.Exists(r.CoverPath)));

        // Leaving and opening the tab again: no request.
        vm.SelectTabCommand.Execute("overview");
        vm.SelectTabCommand.Execute("missing");
        PumpUntil(() => false, 0.3);
        Assert.Equal(2, deezer.Requests);

        // Another page for the same artist (or after a restart): served from the disk cache.
        var (again, _, _) = Make(deezer);
        again.SelectTabCommand.Execute("missing");
        PumpUntil(() => again.MissingAlbums.Count == 1);
        Assert.Equal(2, deezer.Requests);
        Assert.Equal(3, deezer.Covers);
        Assert.True(again.MissingAlbums[0].HasCover);
        vm.Dispose();
        again.Dispose();
    }

    [AvaloniaFact]
    public void ALibraryChange_ComparesAgain_WithoutARequest()
    {
        var deezer = new Deezer();
        var (vm, lib, _) = Make(deezer);
        vm.SelectTabCommand.Execute("missing");
        PumpUntil(() => vm.MissingAlbums.Count == 1);
        var requests = deezer.Requests;

        // "Second Wave" arrives, and the song "Glow" on a compilation.
        var arrived = MakeAlbum("Second Wave", "Nova", "Tide");
        var comp = MakeAlbum("Summer Hits", "Nova", "Glow (Radio Edit)");
        ((List<Album>)lib.Albums).AddRange(new[] { arrived, comp });
        lib.TrackList.AddRange(arrived.Tracks.Concat(comp.Tracks));
        lib.RaiseLibraryUpdated();
        PumpUntil(() => vm.MissingAlbums.Count == 0 && vm.MissingSingles.Count == 1);

        Assert.Empty(vm.MissingAlbums);
        Assert.False(vm.HasMissingAlbums);
        Assert.Equal(new[] { "Afterglow" }, Titles(vm.MissingSingles));
        Assert.Equal(requests, deezer.Requests);
        vm.Dispose();
    }

    [AvaloniaFact]
    public void EverythingOwned_NothingListed_AndOffline_SayWhy()
    {
        var all = new Deezer { Page = """{"data":[{"id":11,"title":"First Light","record_type":"album","release_date":"2019-03-01"}]}""" };
        var (have, _, _) = Make(all);
        have.SelectTabCommand.Execute("missing");
        PumpUntil(() => have.MissingState == ArtistDetailViewModel.MissingStatus.HaveAll);
        Assert.Equal(ArtistDetailViewModel.MissingStatus.HaveAll, have.MissingState);
        Assert.False(string.IsNullOrEmpty(have.MissingStatusText));
        have.Dispose();

        var none = new Deezer { Page = """{"data":[],"total":0}""" };
        var (empty, _, _) = Make(none, artist: "Nova", service: new ArtistDiscographyService(new HttpClient(none), new TestPersistenceService()));
        empty.SelectTabCommand.Execute("missing");
        PumpUntil(() => empty.MissingState == ArtistDetailViewModel.MissingStatus.NothingFound);
        Assert.Equal(ArtistDetailViewModel.MissingStatus.NothingFound, empty.MissingState);
        empty.Dispose();

        var offline = new Deezer { Offline = true };
        var (failed, _, _) = Make(offline, service: new ArtistDiscographyService(new HttpClient(offline), new TestPersistenceService()));
        failed.SelectTabCommand.Execute("missing");
        PumpUntil(() => failed.MissingState == ArtistDetailViewModel.MissingStatus.Failed);
        Assert.Equal(ArtistDetailViewModel.MissingStatus.Failed, failed.MissingState);
        Assert.Equal(1, offline.Requests);

        // Back online: opening the tab again tries again.
        offline.Offline = false;
        failed.SelectTabCommand.Execute("overview");
        failed.SelectTabCommand.Execute("missing");
        PumpUntil(() => failed.MissingAlbums.Count == 1);
        Assert.Equal(ArtistDetailViewModel.MissingStatus.None, failed.MissingState);
        failed.Dispose();
    }

    [AvaloniaFact]
    public void Wishlist_Toggle_FollowsTheList_AndCopyName()
    {
        var deezer = new Deezer();
        var (vm, _, player) = Make(deezer);
        var toasts = new List<PlayerToast>();
        player.ToastRequested += (_, t) => toasts.Add(t);
        vm.SelectTabCommand.Execute("missing");
        PumpUntil(() => vm.MissingAlbums.Count == 1);
        var row = vm.MissingAlbums[0];
        Assert.True(vm.CanWishlist);
        Assert.False(row.IsWishlisted);

        vm.ToggleWishlistCommand.Execute(row);
        Assert.True(row.IsWishlisted);
        var stored = new WishlistService(_wishlistFile).Items.Single();
        Assert.Equal(("album", "Nova", "Second Wave", "2022-06-10"), (stored.Kind, stored.Artist, stored.Title, stored.ReleaseDate));
        Assert.Equal("https://cdn-images.dzcdn.net/images/cover/12/250x250.jpg", stored.CoverUrl);
        Assert.Equal(row.WishlistActionText, Noctis.Localization.Loc.T("ArtistDetail.RemoveFromWishlist"));

        vm.ToggleWishlistCommand.Execute(row);
        Assert.False(row.IsWishlisted);
        Assert.Empty(new WishlistService(_wishlistFile).Items);
        Assert.Equal(new[] { "ArtistDetail.AddedToWishlist", "ArtistDetail.RemovedFromWishlist" }.Select(k => Noctis.Localization.Loc.T(k)),
            toasts.Select(t => t.Headline));

        // A single keeps its kind.
        var single = vm.MissingSingles.First(r => r.Title == "Afterglow");
        vm.ToggleWishlistCommand.Execute(single);
        Assert.Equal("ep", new WishlistService(_wishlistFile).Items.Single().Kind);

        // Copy Name: "Artist - Title", confirmed.
        string? copied = null;
        vm.ClipboardWriter = text => { copied = text; return Task.FromResult(true); };
        vm.CopyReleaseNameCommand.Execute(row);
        PumpUntil(() => copied != null);
        Assert.Equal("Nova - Second Wave", copied);
        Assert.Equal(Noctis.Localization.Loc.T("ArtistDetail.NameCopied"), toasts[^1].Headline);
        Assert.Equal("Nova - Second Wave", toasts[^1].Detail);
        vm.Dispose();
    }

    /// <summary>The Wishlist changed elsewhere (its page, another artist page): the tiles follow;
    /// once the page is disposed it no longer listens.</summary>
    [AvaloniaFact]
    public void TilesFollowTheWishlist_UntilThePageIsDisposed()
    {
        var deezer = new Deezer();
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var wishlist = new WishlistService(_wishlistFile);
        var vm = new ArtistDetailViewModel("Nova", lib, player,
            discography: new ArtistDiscographyService(new HttpClient(deezer), _persistence), wishlist: wishlist);
        vm.SelectTabCommand.Execute("missing");
        PumpUntil(() => vm.MissingAlbums.Count == 2);
        var row = vm.MissingAlbums.First(r => r.Title == "Second Wave");

        wishlist.Add(new WishlistItem { Artist = "Nova", Title = "Second Wave" });
        PumpUntil(() => row.IsWishlisted);
        Assert.True(row.IsWishlisted);
        wishlist.Remove("Nova", "Second Wave");
        PumpUntil(() => !row.IsWishlisted);
        Assert.False(row.IsWishlisted);

        vm.Dispose();
        var handlers = typeof(WishlistService).GetField("Changed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(wishlist) as Delegate;
        Assert.Null(handlers);
    }

    [AvaloniaFact]
    public void NoWishlist_HidesTheAction_NoServiceOrUnknownArtist_HidesTheTab()
    {
        var deezer = new Deezer();
        var (vm, _, _) = Make(deezer, withWishlist: false);
        Assert.False(vm.CanWishlist);
        vm.SelectTabCommand.Execute("missing");
        PumpUntil(() => vm.MissingAlbums.Count == 1);
        vm.ToggleWishlistCommand.Execute(vm.MissingAlbums[0]); // nothing to do, nothing thrown
        Assert.False(vm.MissingAlbums[0].IsWishlisted);
        vm.Dispose();

        var (unknown, _, _) = Make(deezer, artist: "Unknown Artist");
        Assert.False(unknown.ShowMissingTab);
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        Assert.False(new ArtistDetailViewModel("Nova", lib, player).ShowMissingTab);
    }

    /// <summary>Settings › Clear Artwork Cache empties artwork/discography: the tiles on screen
    /// stay and fetch their covers again (the list itself comes from the disk cache, no request).</summary>
    [AvaloniaFact]
    public void ClearArtworkCache_FetchesTheCoversAgain_NotTheList()
    {
        var deezer = new Deezer();
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var http = new HttpClient(deezer);
        var images = new ArtistImageService(http, _persistence);
        var vm = new ArtistDetailViewModel("Nova", lib, player, images: images,
            discography: new ArtistDiscographyService(http, _persistence));
        vm.SelectTabCommand.Execute("missing");
        PumpUntil(() => vm.MissingAlbums.Count == 2 && vm.MissingAlbums.Concat(vm.MissingSingles).All(r => r.HasCover));
        var rows = vm.MissingAlbums.Concat(vm.MissingSingles).ToList();
        Assert.Equal(4, deezer.Covers);
        var pages = deezer.AlbumPages;

        Directory.Delete(Path.Combine(_persistence.DataDirectory, "artwork", "discography"), true);
        images.NotifyCacheCleared();
        PumpUntil(() => deezer.Covers == 8 && rows.All(r => File.Exists(r.CoverPath)));

        Assert.Equal(8, deezer.Covers);
        Assert.All(rows, r => Assert.True(File.Exists(r.CoverPath)));
        Assert.Same(rows[0], vm.MissingAlbums[0]);       // the same tiles, not rebuilt
        Assert.Equal(pages, deezer.AlbumPages);           // no new list asked for
        vm.Dispose();
    }

    /// <summary>A page left while the list loads: the request is cancelled, nothing is shown.</summary>
    [AvaloniaFact]
    public void DisposingThePage_CancelsTheLoad()
    {
        var gate = new TaskCompletionSource();
        var slow = new SlowHandler(gate.Task);
        var service = new ArtistDiscographyService(new HttpClient(slow), _persistence);
        var (vm, _, _) = Make(new Deezer(), service: service);
        vm.SelectTabCommand.Execute("missing");
        PumpUntil(() => slow.Started, 5);
        Assert.True(slow.Started);
        vm.Dispose();
        PumpUntil(() => slow.Cancelled, 5);
        Assert.True(slow.Cancelled);
        Assert.Empty(vm.MissingAlbums);
        gate.TrySetResult();
    }

    private sealed class SlowHandler(Task gate) : HttpMessageHandler
    {
        public volatile bool Started, Cancelled;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Started = true;
            try { await gate.WaitAsync(ct); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    /// <summary>Cost: the comparison runs off the UI thread; what the UI thread does on a library
    /// change is copying the titles and filling the grids. 300 Deezer releases, 200 library releases.</summary>
    [AvaloniaFact]
    public void Refilter_UiThreadTime_300Against200()
    {
        var items = string.Join(",", Enumerable.Range(0, 300).Select(i =>
            $$"""{"id":{{1000 + i}},"title":"Record {{i}}{{(i % 4 == 0 ? " (Deluxe Edition)" : "")}}","record_type":"{{(i % 3 == 0 ? "single" : "album")}}","release_date":"{{1990 + i % 30}}-01-01"}"""));
        var deezer = new Deezer { Page = $"{{\"data\":[{items}]}}" };
        var lib = new FakeLibraryService();
        for (var i = 0; i < 200; i++)
        {
            var a = MakeAlbum($"Record {i * 2}", "Nova", $"Song {i}a", $"Song {i}b", $"Song {i}c");
            ((List<Album>)lib.Albums).Add(a);
            lib.TrackList.AddRange(a.Tracks);
        }
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("Nova", lib, player, discography: new ArtistDiscographyService(new HttpClient(deezer), _persistence));
        vm.SelectTabCommand.Execute("missing");
        PumpUntil(() => vm.MissingAlbums.Count + vm.MissingSingles.Count > 0);
        PumpUntil(() => vm.MissingTask.IsCompleted, 10);
        var shown = vm.MissingAlbums.Count + vm.MissingSingles.Count;

        var first = vm.LastMissingUiMs;
        // A library change that adds one album: the comparison again, from the loaded list.
        var extra = MakeAlbum("Record 1", "Nova", "x");
        ((List<Album>)lib.Albums).Add(extra);
        lib.TrackList.AddRange(extra.Tracks);
        lib.RaiseLibraryUpdated();
        PumpUntil(() => vm.MissingAlbums.Count + vm.MissingSingles.Count == shown - 1);
        PumpUntil(() => vm.MissingTask.IsCompleted, 10);
        _o.WriteLine($"300 Deezer x 200 library releases (600 songs): {shown} tiles; UI thread {first:0.00} ms on open, {vm.LastMissingUiMs:0.00} ms on a library change");
        Assert.True(vm.LastMissingUiMs < 50, $"{vm.LastMissingUiMs:0.0} ms");
        Assert.Equal(150, shown);
        vm.Dispose();
    }
}
