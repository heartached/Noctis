using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #279: pictures of the Wishlist page with eight releases (covers kept on disk, two
/// without, one row just copied): dark at 100 %, Interface Size 200 %, Light, the empty page, and
/// the sidebar with its Wishlist entry. Real rendering only: NOCTIS_TEST_SKIA=1 and
/// NOCTIS_WISHLIST_SHOTS_DIR set.
/// </summary>
[Collection("Localization")]
public class WishlistShotsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wishlist-shots-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ITestOutputHelper _o;

    public WishlistShotsTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static readonly (string Artist, string Title, string Kind, string Date, bool Cover, SKColor A, SKColor B)[] Seeds =
    {
        ("Lorde", "Pure Heroine", "album", "2013-09-27", true, new SKColor(40, 40, 40), new SKColor(120, 120, 120)),
        ("Lorde", "Royals", "single", "2013-06-03", true, new SKColor(30, 60, 90), new SKColor(200, 220, 240)),
        ("Phoebe Bridgers", "Punisher", "album", "2020-06-18", true, new SKColor(70, 20, 30), new SKColor(230, 120, 90)),
        ("boygenius", "the record", "album", "2023-03-31", false, default, default),
        ("Clairo", "Sling", "album", "2021-07-16", true, new SKColor(160, 120, 60), new SKColor(250, 230, 190)),
        ("Mitski", "Be the Cowboy (A Much Longer Deluxe Edition Title That Has To Trim Somewhere)", "album", "2018-08-17", true, new SKColor(150, 30, 40), new SKColor(250, 180, 170)),
        ("Lorde", "The Love Club", "ep", "2012-11-22", true, new SKColor(20, 20, 60), new SKColor(120, 140, 230)),
        ("Japanese Breakfast", "Be Sweet", "single", "", false, default, default),
    };

    private WishlistViewModel Page(bool empty, out WishlistService service)
    {
        service = new WishlistService(Path.Combine(_root, Guid.NewGuid().ToString("N"), "wishlist.json"));
        var covers = new WishlistCoverCache(new HttpClient(new WishlistPageTests.CountingHandler()), Path.Combine(_root, "covers"));
        Directory.CreateDirectory(Path.Combine(_root, "covers"));
        var library = new FakeLibraryService();
        library.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = "Lorde" });
        if (!empty)
        {
            var i = 0;
            foreach (var s in Seeds)
            {
                var url = s.Cover ? $"https://cdn-images.dzcdn.net/cover/{i}.jpg" : "";
                if (s.Cover && covers.CachedPath(url) == null)
                    File.Copy(ArtistOverviewShotsTests.Art(_root, $"art{i}", s.A, s.B), covers.PathFor(url));
                service.Add(new WishlistItem { Artist = s.Artist, Title = s.Title, Kind = s.Kind, ReleaseDate = s.Date, CoverUrl = url });
                i++;
            }
        }
        var vm = new WishlistViewModel(service, library, covers) { CopiedFor = TimeSpan.FromMinutes(5) };
        vm.SetClipboardText = _ => Task.FromResult(true);
        if (!empty) _ = vm.CopyCommand.ExecuteAsync(vm.Albums.First(r => r.Title == "Punisher"));
        return vm;
    }

    [AvaloniaFact]
    public void WishlistPage_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_WISHLIST_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();

        foreach (var (name, width, height, scale, light, empty) in new[]
                 {
                     ("Wishlist page", 1280 - ArtistOverviewShotsTests.SidebarInset, 900, 1.0, false, false),
                     ("Wishlist page narrow", 780 - ArtistOverviewShotsTests.SidebarInset, 900, 1.0, false, false),
                     ("Wishlist page UI 200", 1920 - ArtistOverviewShotsTests.SidebarInset * 2, 1400, 2.0, false, false),
                     ("Wishlist page Light", 1280 - ArtistOverviewShotsTests.SidebarInset, 900, 1.0, true, false),
                     ("Wishlist page empty", 1280 - ArtistOverviewShotsTests.SidebarInset, 600, 1.0, false, true),
                 })
        {
            UiScale.SetFactor(scale);
            var vm = Page(empty, out _);
            var win = new Window
            {
                Width = width, Height = height, Content = new WishlistView { DataContext = vm },
                RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
            };
            try
            {
                win.Show();
                ArtistOverviewShotsTests.Pump(700);
                var path = Path.Combine(dir, $"{name}.png");
                win.CaptureRenderedFrame()!.Save(path);
                _o.WriteLine(path);
            }
            finally
            {
                win.Close();
                vm.Dispose();
                UiScale.SetFactor(1.0);
            }
        }

        // The rail with the entry (after Playlists), expanded.
        var service = new WishlistService(Path.Combine(_root, "rail", "wishlist.json"));
        service.Add(new WishlistItem { Artist = "Lorde", Title = "Melodrama" });
        var sidebarVm = new SidebarViewModel(new TestPersistenceService(), new FakeLibraryService()) { TopBar = new TopBarViewModel(), IsExpanded = true };
        sidebarVm.AttachWishlist(service);
        sidebarVm.SetSelectedNavItemSilently(sidebarVm.NavItems.First(i => i.Key == "wishlist"));
        var rail = new Window
        {
            Width = 260, Height = 640, Content = new SidebarView { DataContext = sidebarVm },
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            rail.Show();
            ArtistOverviewShotsTests.Pump(700);
            var path = Path.Combine(dir, "Sidebar with Wishlist.png");
            rail.CaptureRenderedFrame()!.Save(path);
            _o.WriteLine(path);
        }
        finally { rail.Close(); }
    }
}
