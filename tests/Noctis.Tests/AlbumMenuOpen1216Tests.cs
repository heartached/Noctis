using System.Collections;
using System.Diagnostics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16, owner: "3 dots button freezes before opening" (the album page's round ⋯ menu, on a
/// library of ~8,400 songs / 1,340 albums). The menu's Opened handler worked out Link Tracks
/// From's albums with a pass over every song's credit and built a styled row (cover, title,
/// count) per album into the submenu, and those rows were styled again on every later open
/// whether the submenu was opened or not. The pass now runs once after the page paints (and
/// again only for a new library build), and the rows are built when the submenu opens.
/// </summary>
public class AlbumMenuOpen1216Tests
{
    /// <summary>An album list that counts its enumerations (a whole-library pass).</summary>
    private sealed class CountingAlbums : IReadOnlyList<Album>
    {
        private readonly List<Album> _albums;
        public CountingAlbums(List<Album> albums) => _albums = albums;
        public int Passes { get; set; }
        public Album this[int index] => _albums[index];
        public int Count => _albums.Count;
        public IEnumerator<Album> GetEnumerator() { Passes++; return _albums.GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The owner's library size: 1,340 albums, 8,400 songs, 300 album artists, some
    /// songs crediting a second or third artist. "Artist 7" has 25 albums and is featured on
    /// about a hundred more (Link Tracks From: 25 own + the 40 most shared = 64 for album 3).</summary>
    internal static (FakeLibraryService Lib, List<Album> Albums, Album Target) BigLibrary(string root)
    {
        var lib = new FakeLibraryService();
        var albums = new List<Album>();
        var rnd = new Random(1216);
        for (var a = 0; a < 1340; a++)
        {
            var artistIdx = a < 25 ? 7 : 8 + rnd.Next(292);
            var artist = $"Artist {artistIdx}";
            var name = $"Album {a}" + (a % 5 == 0 ? " - Single" : "");
            var n = 6 + (a < 360 ? 1 : 0);
            var album = new Album { Name = name, Artist = artist, ArtworkPath = Path.Combine(root, "art", $"{a}.jpg") };
            for (var i = 0; i < n; i++)
            {
                var credit = a >= 25 && a % 13 == 0 ? $"{artist} feat. Artist 7"
                    : rnd.Next(4) == 0 ? $"{artist} feat. Artist {8 + rnd.Next(292)} & Artist {8 + rnd.Next(292)}" : artist;
                var t = new Track
                {
                    Id = Guid.NewGuid(), Title = $"Song {a}-{i}", Artist = credit, AlbumArtist = artist, Album = name,
                    TrackNumber = i + 1, DiscNumber = 1, Duration = TimeSpan.FromMinutes(3),
                    FilePath = Path.Combine(root, artist, name, $"{i + 1:00} Song.flac"),
                };
                t.AlbumId = Track.ComputeAlbumId(artist, name);
                album.Tracks.Add(t);
                lib.TrackList.Add(t);
            }
            album.Id = album.Tracks[0].AlbumId;
            album.TrackCount = n;
            albums.Add(album);
            if (artistIdx == 7) lib.ArtistAlbums.Add(album);
        }
        lib.Albums = albums;
        return (lib, albums, albums[3]);
    }

    private static AlbumDetailViewModel Vm(FakeLibraryService lib, Album album)
    {
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        return new AlbumDetailViewModel(album, player, persistence, lib, new SidebarViewModel(persistence, lib), null!);
    }

    private static (AlbumDetailView View, Window Win, MenuFlyout Flyout, Button Button) Mount(AlbumDetailViewModel vm, bool glass = false)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var view = new AlbumDetailView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        if (glass) { GlassMenus.SetHost(win, true); AppGlass.Set(true, Colors.Black, Colors.Black); }
        win.Show();
        Pump();
        var button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AlbumOptionsButton");
        return (view, win, Assert.IsType<MenuFlyout>(button.Flyout), button);
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Hides the flyout and lets its close (pop-out fade) finish.</summary>
    private static async Task Close(MenuFlyout flyout)
    {
        flyout.Hide();
        for (var i = 0; i < 40; i++)
        {
            Pump();
            await Task.Delay(10);
        }
    }

    private static MenuItem Item(MenuFlyout flyout, string tag) =>
        flyout.Items.OfType<MenuItem>().Single(i => (i.Tag as string) == tag);

    private static List<MenuItem> AlbumRows(MenuItem sub) =>
        sub.Items.OfType<MenuItem>().Where(r => r.Classes.Contains("album-link-row")).ToList();

    [AvaloniaFact]
    public async Task OptionsMenu_Open_BuildsNoAlbumRows_TheSubmenuBuildsThemAsItOpens()
    {
        var (lib, _, album) = BigLibrary(TestPaths.Primary("NoSuchMusic1216"));
        var vm = Vm(lib, album);
        var (_, win, flyout, button) = Mount(vm);
        try
        {
            for (var round = 0; round < 2; round++)
            {
                flyout.ShowAt(button);
                Pump();
                var link = Item(flyout, "LinkTracksFrom");
                // Shown with its arrow (the state Fill gave it), no album row built yet.
                Assert.True(link.IsVisible);
                Assert.True(link.HasSubMenu);
                Assert.Empty(AlbumRows(link));
                var placeholder = Assert.IsType<MenuItem>(Assert.Single(link.Items));
                Assert.False(placeholder.IsVisible);
                // No album links in yet: Unlink stays hidden, as before.
                Assert.False(Item(flyout, "UnlinkTracksFrom").IsVisible);

                link.IsSubMenuOpen = true;
                Pump();
                // The same rows, in the same order, as Fill builds (AlbumLinkMenuTests pin those).
                var expected = new MenuItem();
                AlbumLinkMenu.Fill(expected, vm.LinkCandidates, vm.LinkTracksFromCommand);
                Assert.Equal(64, vm.LinkCandidates.Count);
                Assert.Equal(expected.Items.Select(i => i is MenuItem m ? m.CommandParameter : "sep"),
                    link.Items.Select(i => i is MenuItem m ? m.CommandParameter : "sep"));
                Assert.All(AlbumRows(link), r => Assert.Same(vm.LinkTracksFromCommand, r.Command));
                link.IsSubMenuOpen = false;

                await Close(flyout);
                // Closed: back to the one hidden row, so the next open has nothing to restyle.
                Assert.Empty(AlbumRows(link));
                Assert.Single(link.Items);
            }
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task OptionsMenu_Open_DoesNoWholeLibraryPass()
    {
        var (lib, albums, album) = BigLibrary(TestPaths.Primary("NoSuchMusic1216"));
        var counting = new CountingAlbums(albums);
        lib.Albums = counting;
        var vm = Vm(lib, album);
        var (_, win, flyout, button) = Mount(vm);
        try
        {
            // Worked out once the page painted (background priority).
            Assert.True(counting.Passes > 0);
            counting.Passes = 0;
            for (var round = 0; round < 2; round++)
            {
                flyout.ShowAt(button);
                Pump();
                Item(flyout, "LinkTracksFrom").IsSubMenuOpen = true;
                Pump();
                Item(flyout, "LinkTracksFrom").IsSubMenuOpen = false;
                await Close(flyout);
            }
            Assert.Equal(0, counting.Passes);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void LinkCandidates_FollowANewLibraryBuild()
    {
        var (lib, albums, album) = BigLibrary(TestPaths.Primary("NoSuchMusic1216"));
        var vm = Vm(lib, album);
        var before = vm.LinkCandidates;
        Assert.Same(before, vm.LinkCandidates);

        // A rebuild hands out a new album list: a new release by the same artist is offered.
        var t = new Track { Id = Guid.NewGuid(), Title = "New", Artist = "Artist 7", AlbumArtist = "Artist 7", Album = "Brand New", Duration = TimeSpan.FromMinutes(3) };
        t.AlbumId = Track.ComputeAlbumId("Artist 7", "Brand New");
        var added = new Album { Id = t.AlbumId, Name = "Brand New", Artist = "Artist 7", Tracks = { t }, TrackCount = 1 };
        lib.ArtistAlbums.Add(added);
        lib.Albums = albums.Append(added).ToList();

        Assert.Contains(added, vm.LinkCandidates);
        Assert.DoesNotContain(added, before);
    }

    [AvaloniaFact]
    public void OptionsMenu_AnAlbumWithNothingToLink_HidesLinkTracksFrom_AtOpen()
    {
        var (lib, albums, _) = BigLibrary(TestPaths.Primary("NoSuchMusic1216"));
        // An artist with this one album, credited nowhere else.
        var t = new Track { Id = Guid.NewGuid(), Title = "Only", Artist = "Lonely Artist", AlbumArtist = "Lonely Artist", Album = "Alone", Duration = TimeSpan.FromMinutes(3) };
        t.AlbumId = Track.ComputeAlbumId("Lonely Artist", "Alone");
        var alone = new Album { Id = t.AlbumId, Name = "Alone", Artist = "Lonely Artist", Tracks = { t }, TrackCount = 1 };
        lib.TrackList.Add(t);
        lib.Albums = albums.Append(alone).ToList();
        var vm = Vm(lib, alone);
        var (_, win, flyout, button) = Mount(vm);
        try
        {
            flyout.ShowAt(button);
            Pump();
            var link = Item(flyout, "LinkTracksFrom");
            Assert.False(link.IsVisible);
            Assert.Empty(link.Items);
            flyout.Hide();
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// Measurement, not a check: NOCTIS_MENU_PROBE=&lt;file&gt; appends open → first frame and
    /// Link Tracks From open times, the old Opened work (the whole-library pass and every row
    /// built on each open) against the current one, alternated so both see the same machine
    /// load. NOCTIS_TEST_SKIA=1 for real text layout and the glass frost on the raster.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Probe_OpenTimes_BeforeAndAfter(bool glass)
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_MENU_PROBE");
        if (string.IsNullOrEmpty(outFile)) Assert.Skip("measurement: set NOCTIS_MENU_PROBE=<file>");
        var (lib, _, album) = BigLibrary(TestPaths.Primary("NoSuchMusic1216"));
        var vm = Vm(lib, album);
        var (_, win, flyout, button) = Mount(vm, glass);
        var sb = new StringBuilder($"--- glass={glass} skia={Environment.GetEnvironmentVariable("NOCTIS_TEST_SKIA")}\n");
        try
        {
            var oldMode = false;
            flyout.Opened += (_, _) =>
            {
                if (!oldMode) return;
                vm.RefreshUndoGrouping();
                AlbumLinkMenu.Fill(Item(flyout, "LinkTracksFrom"),
                    AlbumLinks.Candidates(vm.Album, lib.GetAlbumsByArtist(vm.Album.Artist), lib.Albums), vm.LinkTracksFromCommand);
                AlbumLinkMenu.Fill(Item(flyout, "UnlinkTracksFrom"), vm.LinkedSourceAlbums, vm.UnlinkTracksFromCommand);
            };
            var open = new Dictionary<bool, List<double>> { [true] = new(), [false] = new() };
            var sub = new Dictionary<bool, List<double>> { [true] = new(), [false] = new() };
            for (var round = 0; round < 20; round++)
            {
                oldMode = round % 2 == 0;
                var sw = Stopwatch.StartNew();
                flyout.ShowAt(button);
                Pump();
                open[oldMode].Add(sw.Elapsed.TotalMilliseconds);
                var link = Item(flyout, "LinkTracksFrom");
                sw.Restart();
                link.IsSubMenuOpen = true;
                Pump();
                sub[oldMode].Add(sw.Elapsed.TotalMilliseconds);
                link.IsSubMenuOpen = false;
                await Close(flyout);
            }
            static string Stat(List<double> l)
            {
                var o = l.Skip(1).OrderBy(x => x).ToList();
                return $"median={o[o.Count / 2]:F1} min={o[0]:F1} max={o[^1]:F1} ms (first={l[0]:F1}, n={o.Count})";
            }
            sb.AppendLine($"  before: open->first frame {Stat(open[true])}; Link Tracks From open {Stat(sub[true])}");
            sb.AppendLine($"  after:  open->first frame {Stat(open[false])}; Link Tracks From open {Stat(sub[false])}");

            // The song menus' own whole-library passes on every open (Other Versions ▸, the
            // playlist page's Badge ▸), for the sweep of the other menus.
            var versions = new List<double>();
            foreach (var t in lib.TrackList.Take(50))
            {
                var sw = Stopwatch.StartNew();
                _ = SongVersions.FindOtherVersions(t, lib.TrackList);
                versions.Add(sw.Elapsed.TotalMilliseconds);
            }
            sb.AppendLine($"  song menu Other Versions pass over {lib.TrackList.Count} songs: {Stat(versions)}");
        }
        finally
        {
            win.Close();
            AppGlass.Clear();
            File.AppendAllText(outFile!, sb.ToString());
        }
    }
}
