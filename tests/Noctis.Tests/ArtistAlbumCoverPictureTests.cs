using System.Net;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using CommunityToolkit.Mvvm.Input;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-04 (jfoifs, "use album picture instead of artist picture"): a wrong downloaded
/// artist picture had no fix but Remove Picture (the placeholder). Use Album Cover makes the
/// artist's newest album cover their picture: saved as a picked picture, so every place that
/// shows the artist's picture shows it, it survives restarts, the refresh sweep never replaces
/// it, and Find Picture Online goes back to the download.
/// </summary>
public class ArtistAlbumCoverPictureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "artistcover-" + Guid.NewGuid().ToString("N"));

    public ArtistAlbumCoverPictureTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string Cover(string name, byte fill)
    {
        var path = Path.Combine(_dir, name + ".jpg");
        File.WriteAllBytes(path, Enumerable.Repeat(fill, 8000).ToArray());
        return path;
    }

    private static Album Release(string name, string artist, int year, ReleaseType type, string? art)
    {
        var id = Guid.NewGuid();
        // The kind comes from the songs' tags (Album.ReleaseType).
        var track = new Track { Id = Guid.NewGuid(), Title = name, Artist = artist, AlbumArtist = artist, Album = name, AlbumId = id,
            Year = year, ReleaseType = type, IsReleaseTypeOverridden = true };
        return new Album { Id = id, Name = name, Artist = artist, Year = year, ArtworkPath = art, Tracks = new List<Track> { track } };
    }

    private sealed class Http : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var url = request.RequestUri!.ToString();
            var response = url.Contains("api.deezer.com/search/artist", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":7,"name":"Nova","nb_fan":5,"picture_xl":"https://images.example/nova.jpg"}]}"""),
                }
                : Jpeg();
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Jpeg()
        {
            var bytes = Enumerable.Repeat((byte)9, 9000).ToArray();
            bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF; bytes[3] = 0xE0;
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    [Fact]
    public void TheNewestAlbumWithACover_SinglesOnlyWhenThereIsNoAlbum()
    {
        var newSingle = Release("New Single", "Nova", 2026, ReleaseType.Single, Cover("single", 1));
        var album = Release("Second Album", "Nova", 2024, ReleaseType.Album, Cover("album2", 2));
        var noArt = Release("Third Album", "Nova", 2025, ReleaseType.Album, null);
        var older = Release("First Album", "Nova", 2020, ReleaseType.Album, Cover("album1", 3));
        var stranger = Release("Other", "Someone Else", 2027, ReleaseType.Album, Cover("other", 4));
        var all = new[] { older, stranger, newSingle, noArt, album };

        Assert.Same(album, ArtistDetailViewModel.AlbumForPicture(all, "Nova"));
        Assert.Same(newSingle, ArtistDetailViewModel.AlbumForPicture(new[] { newSingle, noArt }, "Nova"));
        Assert.Null(ArtistDetailViewModel.AlbumForPicture(new[] { noArt, stranger }, "Nova"));
        // A cover path whose file is gone is no cover.
        File.Delete(album.ArtworkPath!);
        Assert.Same(older, ArtistDetailViewModel.AlbumForPicture(all, "Nova"));
    }

    [Fact]
    public async Task TheCoverIsThePicture_TheSweepNeverReplacesIt_FindPictureOnlineGoesBack()
    {
        using var persistence = new TestPersistenceService();
        var http = new Http();
        var appleRequests = 0;
        var apple = AppleArtistFake.Create(persistence, idLookup: (name, _, _, _) =>
        {
            Interlocked.Increment(ref appleRequests);
            return Task.FromResult((ArtistVideoOutcome.Found, AppleArtistFake.IdOf(name)));
        });
        var service = new ArtistImageService(new HttpClient(http), persistence) { AppleProvider = () => apple };
        await service.PlaceholderPurge;
        var artist = new Artist { Id = Guid.NewGuid(), Name = "Nova" };
        var cover = Cover("cover", 5);

        var path = await service.UseAlbumCoverAsync(artist, cover);
        Assert.Equal(service.GetCachedImagePath(artist.Id), path);
        Assert.Equal(path, artist.ImagePath);
        Assert.Equal(File.ReadAllBytes(cover), File.ReadAllBytes(path!));

        // The background sweep (every start, Artists tab, Home) leaves it alone: no request at all.
        var again = new Artist { Id = artist.Id, Name = "Nova" };
        await new ArtistImageService(new HttpClient(http), persistence) { AppleProvider = () => apple }.FetchAndCacheAsync(new[] { again });
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, appleRequests);
        Assert.Equal(path, again.ImagePath);
        Assert.Equal(File.ReadAllBytes(cover), File.ReadAllBytes(path!));

        // Find Picture Online: Apple Music's picture of the artist.
        Assert.Equal(path, await service.RefetchImageAsync(artist));
        Assert.NotEqual(File.ReadAllBytes(cover), File.ReadAllBytes(path!));
        Assert.Contains("1800x1800bb.jpg", AppleArtistFake.Source(path!));
        Assert.True(service.IsAppleSourced(artist.Id));
        Assert.Equal(0, http.Requests);
    }

    [AvaloniaFact]
    public async Task ArtistPage_UseAlbumCover_ShowsIt_AndIsOfferedOnlyWithACover()
    {
        using var persistence = new TestPersistenceService();
        var service = new ArtistImageService(new HttpClient(new Http()), persistence);
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());

        // No album with a cover: not offered.
        ((List<Album>)lib.Albums).Add(Release("Bare", "Nova", 2021, ReleaseType.Album, null));
        Assert.False(new ArtistDetailViewModel("Nova", lib, player, images: service) { ArtistVideoFetcherProvider = () => null }.CanUseAlbumCover);

        var cover = Cover("page", 6);
        ((List<Album>)lib.Albums).Add(Release("Covered", "Nova", 2022, ReleaseType.Album, cover));
        var page = new ArtistDetailViewModel("Nova", lib, player, images: service) { ArtistVideoFetcherProvider = () => null };
        Assert.True(page.CanUseAlbumCover);
        await page.UseAlbumCoverCommand.ExecuteAsync(null);
        Assert.Equal(service.GetCachedImagePath(page.Artist.Id), page.ImagePath);
        Assert.True(page.HasImage);
        Assert.Equal(File.ReadAllBytes(cover), File.ReadAllBytes(page.ImagePath!));

        // Reopened (a restart reads the same file): the cover is the picture.
        var reopened = new ArtistDetailViewModel("Nova", lib, player, images: service) { ArtistVideoFetcherProvider = () => null };
        Assert.Equal(page.ImagePath, reopened.ImagePath);
    }

    [AvaloniaFact]
    public async Task ArtistsGrid_UseAlbumCover_SetsTheTilesPicture_AndTheMenuRowIsBound()
    {
        using var persistence = new TestPersistenceService();
        var service = new ArtistImageService(new HttpClient(new Http()), persistence);
        var lib = new FakeLibraryService();
        var cover = Cover("grid", 7);
        ((List<Album>)lib.Albums).Add(Release("Covered", "Nova", 2022, ReleaseType.Album, cover));
        var vm = new LibraryArtistsViewModel(lib);
        vm.SetArtistImageService(service);
        var nova = new Artist { Id = LibraryService.ComputeArtistId("Nova"), Name = "Nova" };
        var bare = new Artist { Id = Guid.NewGuid(), Name = "Nobody" };

        Assert.True(vm.CanUseAlbumCover(nova));
        Assert.False(vm.CanUseAlbumCover(bare));
        await vm.UseAlbumCoverAsync(nova);
        Assert.Equal(service.GetCachedImagePath(nova.Id), nova.ImagePath);
        Assert.Equal(File.ReadAllBytes(cover), File.ReadAllBytes(nova.ImagePath!));

        Artist? asked = null;
        var none = new RelayCommand<Artist>(_ => { });
        var menu = new LibraryArtistsView.ArtistTileMenu(new Border(), none, none, none, none, none,
            useAlbumCover: new RelayCommand<Artist>(a => asked = a));
        menu.Bind(nova);
        menu.UseAlbumCover.Command!.Execute(menu.UseAlbumCover.CommandParameter);
        Assert.Same(nova, asked);
    }
}
