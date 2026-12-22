using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17 (Discord, Halil): Cover Flow's three layouts contradicted each other (Classic
/// browsed, Cascade ignored clicks, Collage played at once) and it only showed the queue. Now
/// one rule in every layout and both sources: a click on a side cover brings it to the middle
/// without touching playback, a click on the middle one plays it (or pauses it when it is the
/// one playing); wheel, drag and Left / Right browse; Enter or Space plays the middle one. And
/// "Show: Albums" browses the library's albums, lazily.
/// </summary>
public class CoverFlowEveryLayout1217Tests
{
    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    /// <summary>Queue t0..t5 advanced twice: history [t1, t0], playing t2, up next [t3, t4, t5].</summary>
    private static (PlayerViewModel player, Track[] t) Seed()
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var t = Enumerable.Range(0, 6).Select(i => new Track { Title = $"t{i}", Artist = $"artist{i}", FilePath = $"t{i}.mp3" }).ToArray();
        player.ReplaceQueueAndPlay(t, 0);
        player.PlayFromUpNextAt(0);
        player.PlayFromUpNextAt(0);
        Assert.Same(t[2], player.CurrentTrack);
        return (player, t);
    }

    /// <summary>An album list that counts how often an album is read.</summary>
    private sealed class CountingList : IReadOnlyList<Album>
    {
        private readonly List<Album> _items;
        public int Reads;
        public CountingList(List<Album> items) => _items = items;
        public Album this[int index] { get { Reads++; return _items[index]; } }
        public int Count => _items.Count;
        public IEnumerator<Album> GetEnumerator() { Reads += _items.Count; return _items.GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static List<Album> Library(int count) => Enumerable.Range(0, count).Select(i =>
    {
        var album = new Album { Id = Guid.NewGuid(), Name = $"Album {i}", Artist = $"Artist {i % 97}", Year = 2000 + i % 20, ArtworkPath = $"art{i}.jpg" };
        album.Tracks = Enumerable.Range(1, 2).Select(n => new Track
        {
            Title = $"Album {i} song {n}", Artist = album.Artist, Album = album.Name, AlbumId = album.Id,
            TrackNumber = n, FilePath = $"a{i}-{n}.mp3",
        }).ToList();
        album.TrackCount = album.Tracks.Count;
        return album;
    }).ToList();

    private static (CoverFlowView view, Window window) Show(CoverFlowViewModel vm)
    {
        EnsureAppStyles();
        var view = new CoverFlowView { DataContext = vm };
        var window = new Window { Width = 1600, Height = 900, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        view.FinishLayoutMorph();
        window.UpdateLayout();
        return (view, window);
    }

    private static void Settle(CoverFlowView view)
    {
        Dispatcher.UIThread.RunJobs();
        view.FinishSlide();
        view.FinishLayoutMorph();
        TopLevel.GetTopLevel(view)!.UpdateLayout();
    }

    private static Point CentreOf(Visual v, Window window) =>
        v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), window)!.Value;

    private static void Click(Window window, Point p)
    {
        window.MouseMove(p);
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The +1 cover and the centred cover of each layout.</summary>
    private static (Visual side, Visual centre) Covers(CoverFlowView view, CoverFlowLayout layout) => layout switch
    {
        CoverFlowLayout.Carousel => (view.FindControl<CoverFlowCard>("SlotNext1")!.FindControl<Panel>("ArtworkPanel")!,
                                     view.FindControl<CoverFlowCard>("CenterCard")!.FindControl<Panel>("ArtworkPanel")!),
        CoverFlowLayout.Cascade => (view.FindControl<Border>("CascadeSlotP1")!, view.FindControl<Border>("CascadeCenterCover")!),
        _ => (view.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Tag == "1"),
              view.FindControl<Border>("CollageCenterCover")!),
    };

    [AvaloniaTheory]
    [InlineData(CoverFlowLayout.Carousel)]
    [InlineData(CoverFlowLayout.Cascade)]
    [InlineData(CoverFlowLayout.Collage)]
    public void UpNext_EveryLayout_SideClickCentres_CentreClickPlaysThenPauses(CoverFlowLayout layout)
    {
        var (player, t) = Seed();
        var vm = new CoverFlowViewModel(player) { IsActive = true, Layout = layout };
        var (view, window) = Show(vm);
        try
        {
            var (side, _) = Covers(view, layout);
            Click(window, CentreOf(side, window));
            Assert.Equal(1, vm.BrowseOffset);
            Assert.Same(t[3], vm.FocusedSlot.Track);
            Assert.Same(t[2], player.CurrentTrack);  // playback untouched

            Settle(view);
            var (_, centre) = Covers(view, layout);
            Click(window, CentreOf(centre, window));
            Assert.Same(t[3], player.CurrentTrack);  // the middle one plays
            Assert.True(player.IsPlaying);
            Assert.True(vm.FocusedSlot.IsPlaying);

            Settle(view);
            Click(window, CentreOf(Covers(view, layout).centre, window));
            Assert.Same(t[3], player.CurrentTrack);
            Assert.False(player.IsPlaying);           // ... and pauses when it is the one playing
            Click(window, CentreOf(Covers(view, layout).centre, window));
            Assert.True(player.IsPlaying);

            // Wheel, arrow keys, Enter / Space: the same in every layout.
            window.MouseWheel(CentreOf(Covers(view, layout).centre, window), new Vector(0, -1));
            Assert.Same(t[4], vm.FocusedSlot.Track);
            view.Focus();
            window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            Assert.Same(t[2], vm.FocusedSlot.Track);
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Assert.Same(t[3], vm.FocusedSlot.Track);
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(t[4], player.CurrentTrack);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(CoverFlowLayout.Carousel)]
    [InlineData(CoverFlowLayout.Cascade)]
    [InlineData(CoverFlowLayout.Collage)]
    public void Albums_EveryLayout_SideClickCentres_CentreClickPlaysTheAlbum(CoverFlowLayout layout)
    {
        var (player, _) = Seed();
        var albums = Library(40);
        var vm = new CoverFlowViewModel(player) { IsActive = true, Layout = layout };
        vm.SetAlbumsProvider(() => albums);
        vm.Source = CoverFlowSource.Albums;
        var (view, window) = Show(vm);
        try
        {
            Assert.Same(albums[0], vm.FocusedSlot.Album); // nothing of these plays: the first
            var (side, _) = Covers(view, layout);
            Click(window, CentreOf(side, window));
            Assert.Same(albums[1], vm.FocusedSlot.Album);
            Assert.Equal("t2", player.CurrentTrack!.Title);

            Settle(view);
            Click(window, CentreOf(Covers(view, layout).centre, window));
            Assert.Same(albums[1].Tracks[0], player.CurrentTrack);
            Assert.Equal(PlaySourceKind.Album, player.PlaySource!.Kind);
            Assert.Equal(albums[1].Id.ToString(), player.PlaySource.Id);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Albums_ALargeLibrary_OnlyTheCardsInReachReadAnAlbum_AndTheViewDecodesOnlyThose()
    {
        var (player, _) = Seed();
        var list = new CountingList(Library(5000));
        var playing = list.Count / 2;
        var vm = new CoverFlowViewModel(player) { IsActive = true };
        vm.SetAlbumsProvider(() => list);
        // The playing album (Album.IsCurrent, kept by the player) is where the row starts.
        list[playing].IsCurrent = true;
        list.Reads = 0;
        vm.Source = CoverFlowSource.Albums;
        Assert.Equal($"Album {playing}", vm.FocusedSlot.Title);
        Assert.Equal($"Album {playing - 7}", vm.Row[0].Title);
        Assert.Equal($"Album {playing + 31}", vm.CollageRow[^1].Title);
        Assert.True(vm.FocusedSlot.IsPlaying);

        list.Reads = 0;
        for (var i = 0; i < 5; i++) vm.BrowseBy(1);
        var perStep = list.Reads / 5.0;
        Assert.True(perStep <= 15 + CoverFlowViewModel.CollageSlots, $"{perStep} reads per step");
        Assert.True(vm.Row[RowCentre - 5].IsMarked);   // the playing album keeps its mark
        Assert.False(vm.FocusedSlot.IsPlaying);

        // Ends stop the row.
        Assert.True(vm.BrowseBy(-100_000));
        Assert.Equal("Album 0", vm.FocusedSlot.Title);
        Assert.Null(vm.Row[0].Album);
        Assert.False(vm.BrowseBy(-1));
        Assert.True(vm.BrowseBy(100_000));
        Assert.Equal("Album 4999", vm.FocusedSlot.Title);

        // In the view: every image source is one of the albums in reach of the centre.
        vm.BrowseBy(-2500);
        var centre = 4999 - 2500;
        var (view, window) = Show(vm);
        try
        {
            foreach (var layout in new[] { CoverFlowLayout.Carousel, CoverFlowLayout.Cascade, CoverFlowLayout.Collage })
            {
                vm.Layout = layout;
                Settle(view);
                var sources = view.GetVisualDescendants().OfType<CachedImage>()
                    .Select(c => c.SourcePath).Where(p => !string.IsNullOrEmpty(p)).Distinct().ToList();
                Assert.NotEmpty(sources);
                Assert.All(sources, p =>
                {
                    var i = int.Parse(p!["art".Length..^".jpg".Length]);
                    Assert.InRange(i, centre - 7, centre + CoverFlowViewModel.CollageSlots - 1);
                });
            }
        }
        finally { window.Close(); }
    }

    private const int RowCentre = CoverFlowViewModel.RowSideSlots;

    [AvaloniaFact]
    public void Albums_TitleOpensTheAlbum_CentreClickOnThePlayingAlbumPauses_AListChangeKeepsTheCentre()
    {
        var (player, _) = Seed();
        var albums = Library(10);
        var opened = new List<Album>();
        var vm = new CoverFlowViewModel(player) { IsActive = true };
        vm.SetAlbumsProvider(() => albums);
        vm.SetOpenAlbumAction(opened.Add);
        vm.Source = CoverFlowSource.Albums;
        vm.BrowseBy(3);

        vm.ActivateFocusedCommand.Execute(null);
        Assert.Equal(new[] { albums[3] }, opened);
        Assert.Equal("t2", player.CurrentTrack!.Title); // the title opens, it does not play

        vm.PlayFocusedCommand.Execute(null);
        Assert.Same(albums[3].Tracks[0], player.CurrentTrack);
        albums[3].IsCurrent = true; // the player's now-playing flags (SyncNowPlayingFlags)
        Assert.True(player.IsPlaying);
        vm.PlayFocusedCommand.Execute(null);
        Assert.False(player.IsPlaying);

        // The Albums page re-sorts: the centred album stays centred.
        albums.Reverse();
        vm.OnAlbumsChanged();
        Assert.Equal("Album 3", vm.FocusedSlot.Title);
        Assert.Equal("Album 4", vm.Row[RowCentre - 1].Title);
    }

    [AvaloniaFact]
    public void EmptyQueue_OffersTheAlbums_AndTheSourceSwitchShowsThem()
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var albums = Library(3);
        var vm = new CoverFlowViewModel(player) { IsActive = true };
        vm.SetAlbumsProvider(() => albums);
        Assert.False(vm.HasItems);
        Assert.True(vm.ShowEmptyState);
        Assert.True(vm.ShowAlbumsHint);

        vm.SetSourceCommand.Execute("Albums");
        Assert.True(vm.HasItems);
        Assert.False(vm.ShowAlbumsHint);
        Assert.True(vm.ShowCarousel);
        Assert.Same(albums[0], vm.FocusedSlot.Album);
        Assert.Equal("Album 0", vm.FocusedSlot.Title);
        Assert.Equal("2000", vm.FocusedSlot.Subtitle);
    }

    /// <summary>NOCTIS_TEST_SKIA=1 + NOCTIS_COVERFLOW_SHOTS=&lt;dir&gt; (+ NOCTIS_COVERFLOW_COVERS=&lt;dir of
    /// .jpg covers&gt;): every layout with each source, and the empty queue, as
    /// built-coverflow-&lt;layout&gt;-&lt;source&gt;.png.</summary>
    [AvaloniaFact]
    public void Shots_EveryLayoutAndSource()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_COVERFLOW_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var coversDir = Environment.GetEnvironmentVariable("NOCTIS_COVERFLOW_COVERS");
        var covers = coversDir != null && Directory.Exists(coversDir)
            ? Directory.GetFiles(coversDir, "*.jpg").OrderBy(f => f, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();
        string? Cover(int i) => covers.Length == 0 ? null : covers[i % covers.Length];

        AccentTestHarness.WithAccent("#E74856", Avalonia.Styling.ThemeVariant.Dark, () =>
        {
            var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
                new TestPersistenceService(), new FakeAnimatedCoverService());
            var empty = new CoverFlowViewModel(player) { IsActive = true };
            var (ev, ew) = Show(empty);
            try
            {
                for (var k = 0; k < 20; k++) { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
                ew.CaptureRenderedFrame()!.Save(Path.Combine(dir, "built-coverflow-empty-upnext.png"));
            }
            finally { ew.Close(); }

            var tracks = Enumerable.Range(0, 16).Select(i => new Track
            {
                Title = $"Song {i + 1}", Artist = $"Artist {i % 5 + 1}", Album = $"Album {i + 1}",
                FilePath = $"s{i}.mp3", AlbumArtworkPath = Cover(i),
            }).ToArray();
            player.ReplaceQueueAndPlay(tracks, 0);
            for (var i = 0; i < 6; i++) player.PlayFromUpNextAt(0);
            var albums = Library(30);
            for (var i = 0; i < albums.Count; i++) albums[i].ArtworkPath = Cover(i + 3);

            foreach (var source in new[] { CoverFlowSource.UpNext, CoverFlowSource.Albums })
            foreach (var layout in new[] { CoverFlowLayout.Carousel, CoverFlowLayout.Cascade, CoverFlowLayout.Collage })
            {
                var vm = new CoverFlowViewModel(player) { IsActive = true, Layout = layout };
                vm.SetAlbumsProvider(() => albums);
                vm.Source = source;
                if (source == CoverFlowSource.Albums) vm.BrowseBy(8);
                var (view, window) = Show(vm);
                try
                {
                    Settle(view);
                    for (var k = 0; k < 40; k++)
                    {
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        Dispatcher.UIThread.RunJobs();
                        Thread.Sleep(10);
                    }
                    var name = layout == CoverFlowLayout.Carousel ? "classic" : layout.ToString().ToLowerInvariant();
                    window.CaptureRenderedFrame()!.Save(Path.Combine(dir,
                        $"built-coverflow-{name}-{(source == CoverFlowSource.Albums ? "albums" : "upnext")}.png"));
                }
                finally { window.Close(); }
            }
        });
    }
}
