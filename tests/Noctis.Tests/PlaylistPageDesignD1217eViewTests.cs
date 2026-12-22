using Avalonia;
using Avalonia.Controls;
using Shape = Avalonia.Controls.Shapes.Shape;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The playlist page, design D with the cover wall (owner 12-17e): the page in a window. The three
/// artworks, the centred header and its last row's three groups, the fold (the row pinned at the
/// top with the cover and the name, the artwork gone exactly then, the column names under it), the
/// table, the pager, the strips after the list, right-to-left and the least window.
/// Pictures (opt-in): NOCTIS_TEST_SKIA=1 and NOCTIS_PLAYLIST_SHOTS=folder.
/// </summary>
[Collection("ArtistCredit global configuration")]
public sealed class PlaylistPageDesignD1217eViewTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-playlistd-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _o;

    public PlaylistPageDesignD1217eViewTests(ITestOutputHelper o)
    {
        _o = o;
        ArtistCredit.ResetToDefaults();
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static void Pump(int n = 4) => PlaylistPageDesignD1217eTests.Pump(n);
    private static Task PumpUntil(Func<bool> c, int ms = 5000) => PlaylistPageDesignD1217eTests.PumpUntil(c, ms);

    /// <summary><paramref name="count"/> songs on <paramref name="albums"/> albums with real cover files
    /// (none with <paramref name="albums"/> 0).</summary>
    private List<Track> Songs(int count, int albums)
    {
        var covers = Enumerable.Range(0, Math.Max(1, albums))
            .Select(a => albums == 0 ? null : ArtistOverviewShotsTests.Art(_dir, $"c{a}", CoverWall1217eTests.Palette[a % 12], CoverWall1217eTests.Palette[(a * 5 + 3) % 12]))
            .ToList();
        return Enumerable.Range(0, count).Select(i =>
        {
            var album = albums == 0 ? 0 : i % albums;
            return new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i:000}", Artist = $"Artist {i % 4}", AlbumArtist = $"Artist {i % 4}",
                Album = $"Album {album:00}", AlbumId = new Guid(album + 1, 0, 0, new byte[8]), AlbumArtworkPath = covers[album],
                Duration = TimeSpan.FromSeconds(150 + i), FilePath = Path.Combine(_dir, "m", $"{i:000}.mp3"), FileSize = 4_000_000,
                IsExplicit = i % 7 == 0,
            };
        }).ToList();
    }

    private sealed record Mounted(Window Win, PlaylistView View, PlaylistViewModel Vm, Playlist Playlist, FakeLibraryService Library) : IDisposable
    {
        public ScrollViewer Sv => View.FindControl<ScrollViewer>("PageScrollViewer")!;
        public T C<T>(string name) where T : Control => View.FindControl<T>(name)!;
        public void Dispose() { Win.Close(); Pump(); }
    }

    private async Task<Mounted> Mount(List<Track> songs, double width = 1500, double height = 1000, string? customCover = null,
        bool light = false, bool rtl = false, IEnumerable<Track>? libraryOnly = null)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(songs);
        if (libraryOnly != null) lib.TrackList.AddRange(libraryOnly);
        foreach (var name in lib.TrackList.Select(t => t.Artist).Distinct())
            lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = name, TrackCount = 1, AlbumCount = 1 });
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var pl = new Playlist { Id = Guid.NewGuid(), Name = "Late night drive", TrackIds = songs.Select(t => t.Id).ToList(), CoverArtPath = customCover };
        sidebar.Playlists.Add(pl);
        var vm = new PlaylistViewModel(pl, player, lib, persistence, sidebar);
        var view = new PlaylistView { DataContext = vm };
        var win = new Window
        {
            Width = width, Height = height, Content = view,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
            FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
        };
        win.Show();
        await PumpUntil(() => vm.Tracks.Count == songs.Count && (songs.Count == 0 || view.FindControl<ListBox>("TrackList")!.GetRealizedContainers().Any()));
        Pump(6);
        return new Mounted(win, view, vm, pl, lib);
    }

    /// <summary>The control's box in the window (both corners: a right-to-left page is mirrored).</summary>
    private static Rect InWindow(Control c, Window w)
    {
        var a = c.TranslatePoint(default, w)!.Value;
        var b = c.TranslatePoint(new Point(c.Bounds.Width, c.Bounds.Height), w)!.Value;
        return new Rect(new Point(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), new Point(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));
    }

    /// <summary>The middle of the content column (the page less the scroll bar's 16, which the
    /// header's artwork runs under): the name, the round buttons and the list centre on it.</summary>
    private static double Centre(Mounted m) => m.C<StackPanel>("PageContent").Bounds.Width / 2;

    private static void ScrollTo(Mounted m, double y)
    {
        m.Sv.Offset = new Vector(0, y);
        m.Win.UpdateLayout();
        Pump(2);
    }

    // ── The artwork ──

    [AvaloniaFact]
    public async Task ManyCovers_TheWall_OneCover_ThePicture_NoCover_PlainPage()
    {
        using (var m = await Mount(Songs(12, albums: 6)))
        {
            Assert.Equal(PlaylistHeaderArt.Many, m.Vm.HeaderArt);
            var wall = m.C<CoverWall>("HeaderWall");
            Assert.True(wall.IsEffectivelyVisible);
            Assert.Equal(6, wall.Covers!.Count);
            Assert.True(wall.Grid.Children.Count >= 6 * 2);
            Assert.Equal(m.C<Grid>("Header").Bounds.Size, wall.Bounds.Size);
            Assert.False(m.C<Canvas>("HeaderOne").IsVisible);
            Assert.True(m.C<Shape>("HeaderWallShade").IsVisible);
            Assert.True(m.C<Shape>("HeaderNameScrim").IsVisible);
        }
        using (var m = await Mount(Songs(5, albums: 1)))
        {
            Assert.Equal(PlaylistHeaderArt.One, m.Vm.HeaderArt);
            Assert.False(m.C<CoverWall>("HeaderWall").IsVisible);
            Assert.True(m.C<Canvas>("HeaderOne").IsEffectivelyVisible);
            Assert.Equal(430, m.C<Grid>("Header").Bounds.Height, 1); // the picture does not make the band grow
            var picture = m.C<CachedImage>("HeaderPicture");
            var header = m.C<Grid>("Header");
            // Up to 1040 wide (the window is wider), centred, at least the band's height, from an eighth down.
            Assert.Equal(PlaylistView.PictureMaxWidth, picture.Bounds.Width, 1);
            Assert.Equal(header.Bounds.Width / 2, picture.Bounds.X + picture.Bounds.Width / 2, 1);
            // At its own shape (the headless host's decoded size stands in for the picture's).
            Assert.True(picture.Bounds.Height >= header.Bounds.Height);
            Assert.Equal(-(picture.Bounds.Height - header.Bounds.Height) * ArtistDetailView.HeroPictureCropFromTop, picture.Bounds.Y, 0);
            Assert.IsType<LinearGradientBrush>(picture.OpacityMask); // soft sides
        }
        using (var m = await Mount(Songs(4, albums: 0)))
        {
            Assert.Equal(PlaylistHeaderArt.None, m.Vm.HeaderArt);
            Assert.False(m.C<CoverWall>("HeaderWall").IsVisible);
            Assert.False(m.C<Canvas>("HeaderOne").IsVisible);
            Assert.False(m.C<Shape>("HeaderNameScrim").IsVisible);
            Assert.False(m.C<Border>("HeaderPageFade").IsVisible);
            // The same layout: the name and the row at the bottom of the band.
            Assert.Equal(430, m.C<Grid>("Header").Bounds.Height, 1);
        }
        // A picture of your own wins over the wall.
        var mine = ArtistOverviewShotsTests.Art(_dir, "mine", new SKColor(0x20, 0x40, 0x90), new SKColor(0xE0, 0x80, 0x30));
        using (var m = await Mount(Songs(12, albums: 6), customCover: mine))
        {
            Assert.Equal(PlaylistHeaderArt.One, m.Vm.HeaderArt);
            Assert.Equal(mine, m.C<CachedImage>("HeaderPicture").SourcePath);
        }
    }

    // ── The header ──

    [AvaloniaFact]
    public async Task Header_NameFactsAndDescriptionCentred_TheRowsThreeGroups()
    {
        using var m = await Mount(Songs(30, albums: 8));
        var w = m.Win;
        var header = InWindow(m.C<Grid>("Header"), w);
        Assert.Equal(430, header.Height, 1);
        var centre = Centre(m);
        var name = m.C<TextBlock>("HeaderName");
        Assert.Equal(54, name.FontSize);
        Assert.Equal(centre, InWindow(name, w).Center.X, 0);
        Assert.Equal(centre, InWindow(m.C<TextBlock>("HeaderFacts"), w).Center.X, 0);
        Assert.Contains(m.Vm.TrackCountText, m.C<TextBlock>("HeaderFacts").Text);
        Assert.Contains(m.Vm.CreatedDateDisplay, m.C<TextBlock>("HeaderFacts").Text);
        // No cover tile over the wall (the mockup's "Cover tile: Off").
        Assert.Null(m.View.FindControl<Border>("HeroCover"));

        // The row: "Songs 30" at the leading side, i · Shuffle · Play · ★ · … in the middle, Sort | Filter at the end.
        var bar = InWindow(m.C<Border>("HeaderBar"), w);
        Assert.Equal(header.Bottom, bar.Bottom, 1);
        Assert.Equal(84, bar.Height, 1);
        var songs = InWindow(m.C<StackPanel>("SongsHeading"), w);
        var actions = m.C<StackPanel>("HeroActions");
        var pill = InWindow(m.C<Border>("SortFilterPill"), w);
        // The row's frame is the list's: 40 in from each side (16 more for the scroll bar), at most 1400 wide.
        var inner = header.Width - 40 - PlaylistView.HeaderScrollBarRoom - 40;
        var lead = 40 + Math.Max(0, (inner - 1400) / 2);
        Assert.Equal(lead, songs.X, 1);
        Assert.Equal(lead + Math.Min(inner, 1400), pill.Right, 1);
        Assert.Equal(InWindow(m.C<Grid>("TrackListWrapper"), w).X, songs.X, 1);
        Assert.Equal(centre, InWindow(actions, w).Center.X, 0);
        Assert.Equal(new[] { "HeroAboutButton", "HeroShuffleButton", "HeroPlayButton", "HeroStarButton", "PlaylistOptionsButton" },
            actions.Children.Select(c => c.Name));
        var play = InWindow(m.C<Button>("HeroPlayButton"), w);
        Assert.Equal(62, play.Width, 1);
        Assert.Equal(centre, play.Center.X, 0);
        Assert.Equal(42, m.C<Button>("HeroStarButton").Bounds.Width, 1);
        Assert.Equal(14, actions.Spacing);
        Assert.Equal(224, m.C<TextBox>("FilterBox").Bounds.Width, 1);
        Assert.Equal("30", m.C<TextBlock>("SongsCount").Text);

        // The star is Star in Sidebar, gold once on.
        Assert.False(m.Vm.IsPinned);
        m.C<Button>("HeroStarButton").Command!.Execute(null);
        await PumpUntil(() => m.Vm.IsPinned);
        Assert.True(m.C<Button>("HeroStarButton").GetVisualDescendants().OfType<HeartIcon>().Single().IsFavorite);
        // The Filter field filters this playlist's rows (the search pill's filter).
        m.C<TextBox>("FilterBox").Text = "Song 01";
        await PumpUntil(() => m.Vm.Tracks.Count == 10);
        Assert.Equal("Song 01", m.Vm.SearchText);
        Assert.True(m.C<Button>("FilterClearButton").IsVisible);
    }

    [AvaloniaFact]
    public async Task ShortWindow_SmallerName_NarrowWindow_CloserButtonsShorterFilter()
    {
        using var m = await Mount(Songs(30, albums: 8), width: 1100, height: 700);
        Assert.Equal(44, m.C<TextBlock>("HeaderName").FontSize);
        Assert.Equal(76, m.C<Border>("HeaderBar").Bounds.Height, 1);
        Assert.Equal(10, m.C<StackPanel>("HeroActions").Spacing);
        Assert.Equal(150, m.C<TextBox>("FilterBox").Bounds.Width, 1);
        Assert.Equal(24, InWindow(m.C<StackPanel>("SongsHeading"), m.Win).X, 1);
        Assert.Contains("narrow", m.C<ListBox>("TrackList").Classes);
    }

    // ── The fold ──

    [AvaloniaFact]
    public async Task Scrolling_FoldsTheHeaderIntoItsRow_ArtworkGoneExactlyWhenItPins_AndBack()
    {
        using var m = await Mount(Songs(50, albums: 10), height: 900);
        var w = m.Win;
        var art = m.C<Panel>("HeaderArt");
        var bar = m.C<Border>("HeaderBar");
        var columns = m.C<Border>("ColumnHeaderBar");
        var travel = m.View.FoldTravel;
        Assert.Equal(430 - 84, travel, 1);
        Assert.Equal(1, art.Opacity);
        Assert.False(m.View.IsFolded);
        Assert.True(m.C<StackPanel>("SongsHeading").IsVisible);
        Assert.False(m.C<StackPanel>("PinnedLead").IsVisible);
        Assert.Null(bar.Background); // over the artwork

        ScrollTo(m, travel / 2);
        Assert.Equal(0.5, art.Opacity, 2);
        Assert.False(m.View.IsFolded);
        Assert.Equal(430 - travel / 2 - 84, InWindow(bar, w).Y, 1); // still scrolling with the page

        ScrollTo(m, travel);
        Assert.Equal(0, art.Opacity, 3);
        Assert.True(m.View.IsFolded);
        Assert.Equal(0, InWindow(bar, w).Y, 1);
        Assert.Equal(bar.Bounds.Height, InWindow(columns, w).Y, 1); // the names right under it
        Assert.False(m.C<StackPanel>("SongsHeading").IsVisible);
        Assert.True(m.C<StackPanel>("PinnedLead").IsVisible);
        Assert.True(m.C<Button>("PinnedCover").IsEffectivelyVisible);
        Assert.Equal(m.Vm.Name, m.C<TextBlock>("PinnedName").Text);
        Assert.Equal(m.Vm.PinnedFacts, m.C<TextBlock>("PinnedFacts").Text);
        Assert.IsType<SolidColorBrush>(bar.Background); // opaque page colour: rows pass under it

        // Further down: the row and the names stay at the top, the rows pass under them.
        ScrollTo(m, travel + 700);
        Assert.Equal(0, InWindow(bar, w).Y, 1);
        Assert.Equal(bar.Bounds.Height, InWindow(columns, w).Y, 1);
        Assert.Equal(0, art.Opacity);
        var hit = w.InputHitTest(new Point(w.Width / 2, bar.Bounds.Height + columns.Bounds.Height / 2)) as Visual;
        var chain = new List<string>();
        for (var v = hit; v != null && chain.Count < 8; v = v.GetVisualParent()) chain.Add(v.GetType().Name + "#" + (v as Control)?.Name);
        Assert.True(hit != null && (hit == columns || columns.IsVisualAncestorOf(hit)), "the names are over the rows: " + string.Join(" < ", chain));
        Assert.Equal(m.C<Button>("HeroPlayButton"), (w.InputHitTest(InWindow(m.C<Button>("HeroPlayButton"), w).Center) as Visual)?.FindAncestorOfType<Button>(includeSelf: true));

        // Back up: unfolds the same way.
        ScrollTo(m, travel / 4);
        Assert.Equal(0.75, art.Opacity, 2);
        Assert.False(m.View.IsFolded);
        Assert.True(m.C<StackPanel>("SongsHeading").IsVisible);
        Assert.Null(bar.Background);
        ScrollTo(m, 0);
        Assert.Equal(1, art.Opacity);
    }

    // ── The table ──

    [AvaloniaFact]
    public async Task Table_EveryColumn_HairlinesNotStripes()
    {
        using var m = await Mount(Songs(8, albums: 4));
        var names = m.C<Grid>("ColumnHeaderRow").Children.OfType<TextBlock>().Select(t => t.Text).Where(t => !string.IsNullOrEmpty(t)).ToList();
        Assert.Equal(new[] { "#", "Title", "Album", "Added", "Favorite", "Time" }, names);
        var row = m.C<ListBox>("TrackList").GetRealizedContainers().OfType<ListBoxItem>().First();
        var body = row.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("row-body"));
        Assert.DoesNotContain("even", body.Classes);
        var line = row.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("row-line"));
        Assert.Equal(1, line.Bounds.Height);
        Assert.Equal(0.1, line.Opacity, 2);
        // The row's cells: number, cover with Play, title, artist, album, added, heart, time, "...".
        Assert.Equal("1", row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("row-index")).Text);
        Assert.Contains(row.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("art-play-overlay"));
        Assert.Contains(row.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("heart-btn"));
        Assert.Contains(row.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("album-btn"));
        Assert.Contains(row.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("added-cell"));
        Assert.Contains(row.GetVisualDescendants().OfType<PathIcon>(), i => i.Classes.Contains("row-dots-icon"));
    }

    /// <summary>12-18 (owner): a row's "..." takes the row's text colour (white on a dark theme, the
    /// theme's text on a light one), not the accent; on the playing row the row's own foreground.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Table_RowDots_TakeTheRowTextColour_NotTheAccent(bool light)
    {
        using var m = await Mount(Songs(6, albums: 2), light: light);
        Color Res(string key)
        {
            Assert.True(m.View.TryFindResource(key, m.View.ActualThemeVariant, out var r));
            return r is ISolidColorBrush b ? b.Color : (Color)r!;
        }
        var row = m.C<ListBox>("TrackList").GetRealizedContainers().OfType<ListBoxItem>().First();
        var body = row.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("row-body"));
        var dots = row.GetVisualDescendants().OfType<PathIcon>().Single(i => i.Classes.Contains("row-dots-icon"));
        var text = Res("SystemControlForegroundBaseHighBrush");
        Assert.Equal(text, ((ISolidColorBrush)dots.Foreground!).Color);
        Assert.NotEqual(Res("AccentTextExactBrush"), ((ISolidColorBrush)dots.Foreground!).Color);

        body.Classes.Add("now-playing");
        Pump(2);
        Assert.Equal(Res("NowPlayingRowForegroundBrush"), ((ISolidColorBrush)dots.Foreground!).Color);
        body.Classes.Remove("now-playing");
        Pump(2);
        Assert.Equal(text, ((ISolidColorBrush)dots.Foreground!).Color);

        // The lifted drag card's "..." too.
        var dragDots = m.C<Grid>("PlaylistDragRow").Children.OfType<PathIcon>().Single();
        Assert.Equal(text, ((ISolidColorBrush)dragDots.Foreground!).Color);
    }

    // ── The pager ──

    [AvaloniaFact]
    public async Task Pager_PastFifty_NumbersCarryOn_ANewPageBringsTheListTopIntoView()
    {
        using var m = await Mount(Songs(120, albums: 12), height: 900);
        var pager = m.C<StackPanel>("Pager");
        Assert.True(pager.IsVisible);
        Assert.Equal("1–50 of 120", m.C<TextBlock>("PageRange").Text);
        Assert.False(m.C<Button>("PagePrevious").IsEffectivelyEnabled);
        // After the list, before the strips.
        Assert.True(InWindow(pager, m.Win).Y > InWindow(m.C<Grid>("TrackListWrapper"), m.Win).Bottom - 1);

        ScrollTo(m, 2500);
        m.C<Button>("PageNext").Command!.Execute(null);
        Pump(4);
        Assert.Equal("51–100 of 120", m.C<TextBlock>("PageRange").Text);
        Assert.Equal(m.View.FoldTravel, m.Sv.Offset.Y, 1); // the row pinned, the new page's first song under the names
        var first = m.C<ListBox>("TrackList").GetRealizedContainers().OfType<ListBoxItem>().OrderBy(c => c.Bounds.Y).First();
        Assert.Equal("51", first.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("row-index")).Text);

        // Ctrl+A selects the page on show; the selection bar counts it truly.
        m.View.Focus();
        m.Win.KeyPress(Key.A, TestKeys.Primary, PhysicalKey.A, "a");
        m.Win.KeyRelease(Key.A, TestKeys.Primary, PhysicalKey.A, "a");
        Pump();
        Assert.Equal(50, m.Vm.Selection.Count);
        Assert.Equal(m.Vm.Tracks.Skip(50).Take(50), m.View.GetSelectedTracks());
        // Another page puts it down.
        m.C<Button>("PageNext").Command!.Execute(null);
        Pump(4);
        Assert.Equal(0, m.Vm.Selection.Count);
    }

    [AvaloniaFact]
    public async Task FiftyOrFewer_NoPager()
    {
        using var m = await Mount(Songs(50, albums: 5));
        Assert.False(m.C<StackPanel>("Pager").IsVisible);
    }

    [AvaloniaFact]
    public async Task DragOnPageTwo_WritesTheSongsPlaceInTheWholePlaylist()
    {
        using var m = await Mount(Songs(60, albums: 6), height: 1100);
        m.Vm.NextPageCommand.Execute(null);
        Pump(6);
        var list = m.C<ListBox>("TrackList");
        await PumpUntil(() => list.GetRealizedContainers().Count() == 10);
        ListBoxItem Row(string title) => list.GetRealizedContainers().OfType<ListBoxItem>().First(c => ((Track)c.DataContext!).Title == title);
        Point Grip(ListBoxItem row) => row.TranslatePoint(new Point(17, row.Bounds.Height - 20), m.Win)!.Value;
        var start = Grip(Row("Song 052"));
        var end = Grip(Row("Song 055")) + new Point(0, 8);
        m.Win.MouseMove(start, RawInputModifiers.None);
        m.Win.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        Pump();
        for (var i = 1; i <= 12; i++)
        {
            m.Win.MouseMove(start + (end - start) * (i / 12.0), RawInputModifiers.LeftMouseButton);
            Pump(1);
        }
        m.Win.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        string Order() => string.Join(",", m.Playlist.TrackIds.Skip(50).Take(6).Select(id => m.Library.GetTrackById(id)!.Title[5..]));
        await PumpUntil(() => Order() != "050,051,052,053,054,055", 3000);
        Assert.Equal("050,051,053,054,055,052", Order());
        Assert.Equal("Song 049", m.Library.GetTrackById(m.Playlist.TrackIds[49])!.Title); // page one untouched
    }

    // ── After the list ──

    [AvaloniaFact]
    public async Task FeaturedArtistsAndSuggested_AreTwoStripsAfterTheList()
    {
        var extra = Songs(6, albums: 2).Select(t => { t.Title = "Extra " + t.Title; t.Id = Guid.NewGuid(); return t; }).ToList();
        using var m = await Mount(Songs(12, albums: 4), libraryOnly: extra);
        await PumpUntil(() => m.Vm.HasSuggestions && m.Vm.HasFeaturedArtists);
        Pump(4);
        var strips = m.C<StackPanel>("Strips");
        Assert.True(strips.IsVisible);
        Assert.True(InWindow(strips, m.Win).Y >= InWindow(m.C<Grid>("ListSection"), m.Win).Bottom - 0.5);
        Assert.Equal(4, m.C<ItemsControl>("FeaturedArtistsStrip").GetRealizedContainers().Count());
        Assert.Equal(3, m.C<ItemsControl>("SuggestedStrip").GetRealizedContainers().Count());
        Assert.Same(m.Vm.OpenFeaturedArtistsCommand, m.C<Button>("FeaturedArtistsLink").Command);
        Assert.Same(m.Vm.RefreshSuggestionsCommand, m.C<Button>("RefreshSuggestionsButton").Command);
        // The list has the page's whole width (no rail beside it).
        Assert.Equal(Math.Min(1400, m.C<StackPanel>("PageContent").Bounds.Width - 80), m.C<Grid>("TrackListWrapper").Bounds.Width, 1);
        // The "..." menu's Hide Featured Artists & Suggestions takes the strips away.
        m.Vm.ToggleSideRailCommand.Execute(null);
        Pump();
        Assert.False(strips.IsVisible);
    }

    // ── Right-to-left, the least window ──

    [AvaloniaFact]
    public async Task RightToLeft_TheRowMirrors()
    {
        using var m = await Mount(Songs(20, albums: 5), rtl: true);
        var w = m.Win;
        var width = m.C<Grid>("Header").Bounds.Width;
        var songs = InWindow(m.C<StackPanel>("SongsHeading"), w);
        var pill = InWindow(m.C<Border>("SortFilterPill"), w);
        // Window coordinates are mirrored with the page: the leading side is the right.
        Assert.True(songs.Center.X > width / 2, $"Songs at {songs}");
        Assert.True(pill.Center.X < width / 2, $"Sort | Filter at {pill}");
        // Mirrored, the content column's middle is 8 to the right of the page's (the scroll bar's 16 on the left).
        Assert.Equal(width - Centre(m), InWindow(m.C<StackPanel>("HeroActions"), w).Center.X, 0);
    }

    [AvaloniaFact]
    public async Task LeastWindow_TheRowFoldsOntoTwoLines_NothingOverlaps_AndStillPins()
    {
        using var m = await Mount(Songs(30, albums: 6), width: 780, height: 500);
        var w = m.Win;
        var row = m.C<LeadCentreEndPanel>("HeaderRow");
        Assert.True(row.IsStacked);
        var actions = InWindow(m.C<StackPanel>("HeroActions"), w);
        var songs = InWindow(m.C<StackPanel>("SongsHeading"), w);
        var pill = InWindow(m.C<Border>("SortFilterPill"), w);
        Assert.True(songs.Y >= actions.Bottom && pill.Y >= actions.Bottom, "Songs and Sort | Filter on the second line");
        Assert.False(songs.Intersects(pill));
        Assert.True(pill.Right <= w.Width - 16 - 24 + 0.5 && songs.X >= 24 - 0.5);
        Assert.Equal(Centre(m), actions.Center.X, 0);
        // Taller row, same fold.
        var bar = m.C<Border>("HeaderBar");
        Assert.True(bar.Bounds.Height > 84);
        ScrollTo(m, m.View.FoldTravel + 50);
        Assert.True(m.View.IsFolded);
        Assert.Equal(0, InWindow(bar, w).Y, 1);
        Assert.Equal(0, m.C<Panel>("HeaderArt").Opacity);
    }

    // ── Pictures for the lead (opt-in): NOCTIS_TEST_SKIA=1, NOCTIS_PLAYLIST_SHOTS=folder ──

    [AvaloniaFact]
    public async Task Shots_ManyOneEmptyPinnedLightLeast()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_SHOTS");
        Assert.SkipUnless(HeadlessTestApp.RealRendering && !string.IsNullOrEmpty(dir), "set NOCTIS_TEST_SKIA=1 and NOCTIS_PLAYLIST_SHOTS");
        Directory.CreateDirectory(dir!);

        async Task Shot(Mounted m, string name, double scroll = 0)
        {
            await PumpUntil(() => m.Win.GetVisualDescendants().OfType<CachedImage>().Where(i => i.IsEffectivelyVisible && !string.IsNullOrEmpty(i.SourcePath)).All(i => i.Source != null), 5000);
            if (scroll > 0) ScrollTo(m, scroll);
            ArtistOverviewShotsTests.Pump(300);
            using var frame = m.Win.CaptureRenderedFrame()!;
            frame.Save(Path.Combine(dir!, name + ".png"));
        }

        var mine = ArtistOverviewShotsTests.Art(_dir, "one", new SKColor(0x1B, 0x27, 0x31), new SKColor(0xD8, 0x9A, 0x4A));
        var extra = Songs(6, albums: 3).Select(t => { t.Title = "Extra " + t.Title; t.Id = Guid.NewGuid(); return t; }).ToList();
        using (var m = await Mount(Songs(31, albums: 14), width: 1600, height: 1000, libraryOnly: extra))
        {
            await Shot(m, "D-many");
            await Shot(m, "D-pinned", m.View.FoldTravel + 300);
            await Shot(m, "D-halfway", m.View.FoldTravel / 2);
            ScrollTo(m, 100_000);
            await Shot(m, "D-strips");
        }
        using (var m = await Mount(Songs(8, albums: 3), width: 1600, height: 1000, customCover: mine))
            await Shot(m, "D-one");
        using (var m = await Mount(Songs(6, albums: 0), width: 1600, height: 1000))
            await Shot(m, "D-empty-covers");
        using (var m = await Mount(new List<Track>(), width: 1600, height: 1000))
            await Shot(m, "D-empty-playlist");
        using (var m = await Mount(Songs(31, albums: 14), width: 1600, height: 1000, light: true, libraryOnly: extra))
        {
            await Shot(m, "D-light");
            await Shot(m, "D-light-pinned", m.View.FoldTravel + 300);
        }
        using (var m = await Mount(Songs(31, albums: 14), width: 780, height: 500))
        {
            await Shot(m, "D-least");
            await Shot(m, "D-least-pinned", m.View.FoldTravel + 120);
        }
        using (var m = await Mount(Songs(120, albums: 14), width: 1600, height: 1000))
            await Shot(m, "D-pager", 100_000);
        using (var m = await Mount(Songs(31, albums: 14), width: 1600, height: 1000, rtl: true))
            await Shot(m, "D-rtl");
    }
}
