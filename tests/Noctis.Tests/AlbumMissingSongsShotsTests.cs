using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-15: pictures of the album page with three of After Hours' fourteen songs, the
/// "11 more songs on this album" line folded and unfolded (two rows on the Wishlist), dark and
/// Light, at 100 % and Interface Size 200 %, one on a cover tint; and the Wishlist page with its
/// Songs group. Real rendering only: NOCTIS_TEST_SKIA=1 and NOCTIS_MISSING_SHOTS_DIR set.
/// </summary>
[Collection("Localization")]
public class AlbumMissingSongsShotsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "missing-shots-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ITestOutputHelper _o;

    public AlbumMissingSongsShotsTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static Track Song(Guid albumId, string title, int number, int seconds, bool isExplicit = true) => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = "The Weeknd", AlbumArtist = "The Weeknd", Album = "After Hours",
        AlbumId = albumId, TrackNumber = number, TrackCount = 14, DiscNumber = 1, Year = 2020, IsExplicit = isExplicit,
        FilePath = TestPaths.Primary("Music", "After Hours", $"{number:00}.flac"), Duration = TimeSpan.FromSeconds(seconds),
    };

    [AvaloniaFact]
    public async Task AlbumPage_And_Wishlist_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_MISSING_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();
        var app = Application.Current!;
        var before = app.RequestedThemeVariant;
        var wishlist = new WishlistService(Path.Combine(_root, "wishlist.json"));

        try
        {
            foreach (var (name, scale, light, expanded, tint) in new[]
                     {
                         ("album folded dark", 1.0, false, false, (Color?)null),
                         ("album open dark", 1.0, false, true, null),
                         ("album open light", 1.0, true, true, null),
                         ("album open dark ui200", 2.0, false, true, null),
                         ("album open light ui200", 2.0, true, true, null),
                         ("album open tint", 1.0, false, true, Color.Parse("#7A1E22")),
                         ("album open light tint", 1.0, true, true, Color.Parse("#E8D7B0")),
                     })
            {
                UiScale.SetFactor(scale);
                app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
                var lib = new FakeLibraryService();
                var persistence = new TestPersistenceService();
                var albumId = Guid.NewGuid();
                var songs = new List<Track> { Song(albumId, "Alone Again", 1, 251), Song(albumId, "Too Late", 2, 240), Song(albumId, "Blinding Lights", 9, 200, false) };
                lib.TrackList.AddRange(songs);
                lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = "The Weeknd" });
                var album = new Album { Id = albumId, Name = "After Hours", Artist = "The Weeknd", Year = 2020, Tracks = songs, TrackCount = 3,
                    TotalDuration = TimeSpan.FromSeconds(691) };
                ((List<Album>)lib.Albums).Add(album);
                var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
                var vm = new AlbumDetailViewModel(album, player, persistence, lib, new SidebarViewModel(persistence, lib),
                    new RebuildKeepsScroll223Tests.NoLastFm());
                vm.AttachMissingSongs(AlbumTracklistServiceTests.Create(new AlbumTracklistServiceTests.DeezerFake(), persistence), wishlist);
                var win = new Window
                {
                    Width = (1280 - ArtistOverviewShotsTests.SidebarInset) * scale, Height = (expanded ? 1180 : 640) * scale,
                    Content = new AlbumDetailView { DataContext = vm },
                    RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
                    Background = new SolidColorBrush(Color.Parse(light ? "#F5F5F5" : "#141414")),
                };
                try
                {
                    win.Show();
                    Dispatcher.UIThread.RunJobs();
                    await vm.MissingSongsTask;
                    vm.ApplyTint(tint);
                    if (expanded)
                    {
                        vm.ToggleMissingSongsCommand.Execute(null);
                        if (wishlist.Count == 0)
                        {
                            vm.ToggleMissingSongWishlistCommand.Execute(vm.MissingSongs[2]);
                            vm.ToggleMissingSongWishlistCommand.Execute(vm.MissingSongs[5]);
                        }
                    }
                    ArtistOverviewShotsTests.Pump(700);
                    var path = Path.Combine(dir, $"{name}.png");
                    win.CaptureRenderedFrame()!.Save(path);
                    _o.WriteLine($"{path}: rows {vm.MissingSongs.Count}, header '{vm.MissingSongsHeader}'");
                }
                finally
                {
                    win.Close();
                    vm.Dispose();
                    UiScale.SetFactor(1.0);
                }
            }

            // The Wishlist page with the two songs and a release.
            wishlist.Add(new WishlistItem { Artist = "The Weeknd", Title = "Dawn FM", Kind = "album", ReleaseDate = "2022-01-07" });
            foreach (var (name, scale, light) in new[] { ("wishlist dark", 1.0, false), ("wishlist light", 1.0, true), ("wishlist dark ui200", 2.0, false) })
            {
                UiScale.SetFactor(scale);
                app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
                var page = new WishlistViewModel(wishlist, new FakeLibraryService());
                var win = new Window
                {
                    Width = (1280 - ArtistOverviewShotsTests.SidebarInset) * scale, Height = 560 * scale,
                    Content = new WishlistView { DataContext = page },
                    RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
                };
                try
                {
                    win.Show();
                    ArtistOverviewShotsTests.Pump(600);
                    var path = Path.Combine(dir, $"{name}.png");
                    win.CaptureRenderedFrame()!.Save(path);
                    _o.WriteLine($"{path}: {page.CountText}");
                }
                finally
                {
                    win.Close();
                    page.Dispose();
                    UiScale.SetFactor(1.0);
                }
            }
        }
        finally
        {
            app.RequestedThemeVariant = before;
        }
    }
}
