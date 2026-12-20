using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-08 ("major D ark"): an album tagged with many genres pushed the info line under
/// the cover (genres · date · tracks · length · Lossless) past its room: under the Albums /
/// artist page Cover Flow the Lossless badge went off the caption (cut off at a larger
/// Interface Size), and on the lyrics page the line was cut at the column's edge after the
/// fifth genre (year, track count and badge gone). The genres now get the room the rest of the
/// line leaves and scroll inside it, like a long title; the rest always shows in full.
/// Arranged headlessly at the reporter's 1366×768 window, at Interface Size 100 / 150 / 200 %.
/// Pictures: NOCTIS_TEST_SKIA=1 and NOCTIS_GENRE_SHOTS_DIR set.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class GenreLineOverflowTests : IDisposable
{
    internal const string TenGenres = "Pop;Contemporary R&B;Dance-Pop;Pop Rap;Electropop;Europop;Teen Pop;Electronic;Hip Hop;Ballad";
    internal const string FiveGenres = "Contemporary R&B;Electronic;Jazz;Reggae;Alternative R&B";
    internal const string TwoGenres = "Pop;Electronic";

    private readonly ITestOutputHelper _o;

    public GenreLineOverflowTests(ITestOutputHelper o)
    {
        _o = o;
        UiScale.Install();
    }

    public void Dispose() => UiScale.SetFactor(1.0);

    private static Album MakeAlbum(string genres, int tracks = 17)
    {
        var id = Guid.NewGuid();
        var album = new Album
        {
            Id = id, Name = "Trilogy", Artist = "The Weeknd", Year = 2012, Genre = genres, TrackCount = tracks,
            TotalDuration = TimeSpan.FromMinutes(57), Tracks = new List<Track>(),
        };
        for (var i = 0; i < tracks; i++)
            album.Tracks.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = "The Weeknd", AlbumArtist = "The Weeknd", Album = "Trilogy",
                AlbumId = id, TrackNumber = i + 1, Year = 2012, Genre = genres, Duration = TimeSpan.FromMinutes(3.3),
                FilePath = $"C:/music/{i:00}.flac", Codec = "FLAC", SampleRate = 44100, BitsPerSample = 16,
            });
        return album;
    }

    private static Rect Drawn(Visual control, Visual root)
    {
        var a = control.TranslatePoint(default, root)!.Value;
        var b = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), root)!.Value;
        return new Rect(a, b);
    }

    /// <summary>The part of <paramref name="control"/> that is not clipped away by an ancestor
    /// up to <paramref name="root"/> (ClipToBounds ancestors), in root coordinates.</summary>
    private static Rect VisiblePart(Visual control, Visual root)
    {
        var rect = Drawn(control, root);
        for (var v = control.GetVisualParent(); v != null && !ReferenceEquals(v, root); v = v.GetVisualParent())
            if (v.ClipToBounds)
                rect = rect.Intersect(Drawn(v, root));
        return rect.Intersect(new Rect(root.Bounds.Size));
    }

    private static void AssertFullyVisible(Visual control, Visual root, string what)
    {
        var drawn = Drawn(control, root);
        var visible = VisiblePart(control, root);
        Assert.True(drawn.Width > 0, $"{what} has no width");
        Assert.True(Math.Abs(visible.Width - drawn.Width) < 0.75 && Math.Abs(visible.Height - drawn.Height) < 0.75,
            $"{what} drawn {drawn} but only {visible} of it is visible");
    }

    // ── Albums / artist page Cover Flow (AlbumCarousel) ─────────────────────────

    private static (AlbumCarousel C, Window W) ShowCarousel(Album album, double width, double height, double scale)
    {
        UiScale.SetFactor(scale);
        var albums = new List<Album> { MakeAlbum(TwoGenres), album, MakeAlbum(TwoGenres) };
        var carousel = new AlbumCarousel { Albums = albums };
        var win = new Window
        {
            Width = width, Height = height, Content = carousel, RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            Background = new SolidColorBrush(Color.Parse("#141414")),
            FontFamily = new FontFamily("fonts:Inter#Inter"),
        };
        win.Show();
        carousel.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Right, Source = carousel });
        for (var i = 0; i < 400 && Math.Abs(carousel.Position - carousel.TargetIndex) > 0; i++) carousel.StepGlide(1 / 60.0);
        ArtistOverviewShotsTests.Pump(150);
        return (carousel, win);
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void Carousel_ManyGenres_KeepTheLosslessBadgeAndTheFactsInView(double scale)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        // The reporter's Albums page: a 1366 window less the sidebar, the carousel below the bar.
        var (c, w) = ShowCarousel(MakeAlbum(TenGenres), 1366 - 240, 600, scale);
        try
        {
            Assert.Equal(1, c.TargetIndex);
            AssertFullyVisible(c.CaptionQuality, c, "Lossless badge");
            AssertFullyVisible(c.CaptionFacts, c, "year");
            Assert.Equal("2012", c.CaptionFacts.Text);
            // One line: the badge sits on the facts' line, after them.
            Assert.Equal(Drawn(c.CaptionFacts, c).Center.Y, Drawn(c.CaptionQuality, c).Center.Y, 0);
            Assert.True(Drawn(c.CaptionQuality, c).Left >= Drawn(c.CaptionFacts, c).Right - 0.5);
            // The genres scroll in the room left of the facts, and never under them.
            Assert.True(c.CaptionGenres.IsEffectivelyVisible);
            Assert.Equal(Track.DotGenres(TenGenres), c.CaptionGenres.Text);
            Assert.True(VisiblePart(c.CaptionGenres, c).Right <= Drawn(c.CaptionFacts, c).Left + 0.5);
            Assert.True(c.CaptionGenres.IsScrolling);
            // Half strength through the brush, not Opacity (an Opacity above the marquee's edge
            // fade is applied twice: the genres drew at a quarter, measured 78 vs 137 grey).
            Assert.Equal(1, c.CaptionGenres.Opacity);
            var text = (Avalonia.Media.ISolidColorBrush)c.GetValue(Avalonia.Controls.Documents.TextElement.ForegroundProperty)!;
            var genres = (Avalonia.Media.ISolidColorBrush)c.CaptionGenres.Foreground!;
            Assert.Equal((text.Color, text.Opacity * 0.5), (genres.Color, genres.Opacity));
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public void Carousel_FewGenres_OneLineAsBefore_NoScrolling()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var (c, w) = ShowCarousel(MakeAlbum(TwoGenres), 1366 - 240, 600, 1.0);
        try
        {
            AssertFullyVisible(c.CaptionGenres, c, "genres");
            AssertFullyVisible(c.CaptionQuality, c, "Lossless badge");
            // Text that fits does not scroll and keeps its natural width: one centred line.
            Assert.False(c.CaptionGenres.IsScrolling);
            var line = Drawn(c.CaptionGenres, c).Union(Drawn(c.CaptionQuality, c));
            // Within a pixel: the caption and the line each snap to whole pixels (12-20: with
            // the year alone on the line the two snaps add up to one).
            Assert.InRange(line.Center.X - c.Bounds.Width / 2, -1, 1);
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public void Carousel_NoGenres_NoLeadingDot()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var (c, w) = ShowCarousel(MakeAlbum(""), 1366 - 240, 600, 1.0);
        try
        {
            Assert.False(c.CaptionGenres.IsVisible);
            Assert.StartsWith("2012", c.CaptionFacts.Text);
        }
        finally { w.Close(); }
    }

    /// <summary>Owner 12-20, the Albums carousel's caption: the E badge is the Albums grid's small
    /// one (compact, an 8 px glyph, 4 px after the title, centred on the title line; it was the
    /// album header's 16 px badge, nudged up); the facts are the year alone (the full date, "1
    /// track" and the length are gone); the Lossless pop-up's lines carry the album page's
    /// brushes (they took the pop-up's white).</summary>
    [AvaloniaFact]
    public void Carousel_Caption_SmallCentredExplicitBadge_YearOnly_AlbumPagePopupBrushes()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var album = MakeAlbum(TwoGenres);
        album.Tracks[0].IsExplicit = true;
        var (c, w) = ShowCarousel(album, 1366 - 240, 600, 1.0);
        try
        {
            Assert.Equal(1, c.TargetIndex);
            Assert.Equal("2012", c.CaptionFacts.Text);

            var badge = c.CaptionExplicit;
            Assert.True(badge.IsEffectivelyVisible);
            Assert.Contains("explicit-badge", badge.Classes);
            Assert.Contains("compact", badge.Classes);
            Assert.Equal(12, badge.Bounds.Height);
            // No upward nudge (the big header badge has one).
            Assert.True(badge.RenderTransform is null or Avalonia.Media.Transformation.TransformOperations { IsIdentity: true });
            var glyph = Assert.IsType<TextBlock>(badge.Child);
            Assert.Equal(8, glyph.FontSize);
            Assert.Contains("compact", glyph.Classes);
            var title = Drawn(c.CaptionTitleBlock, c);
            var drawn = Drawn(badge, c);
            Assert.InRange(drawn.Left - title.Right, 3.5, 4.5);
            Assert.InRange(drawn.Center.Y - title.Center.Y, -1, 1);

            // The same badge as an Albums tile's title builds.
            var tile = new Noctis.Controls.HighlightTextBlock { DisplayText = "Trilogy", IsExplicit = true };
            var tileBadge = (Border)tile.Inlines!.OfType<Avalonia.Controls.Documents.InlineUIContainer>().Single().Child;
            Assert.Equal(tileBadge.Margin, badge.Margin);
            Assert.Equal(tileBadge.Classes.OrderBy(x => x), badge.Classes.OrderBy(x => x));
            Assert.Equal(((TextBlock)tileBadge.Child!).FontSize, glyph.FontSize);
            Assert.Equal(((TextBlock)tileBadge.Child!).Opacity, glyph.Opacity);

            var tip = Assert.IsType<StackPanel>(ToolTip.GetTip(c.CaptionQuality));
            var lines = tip.Children.OfType<TextBlock>().ToList();
            Assert.Equal(3, lines.Count);
            Assert.True(Application.Current!.TryGetResource("SystemControlForegroundBaseHighBrush", w.ActualThemeVariant, out var high));
            Assert.True(Application.Current!.TryGetResource("SystemControlForegroundBaseMediumBrush", w.ActualThemeVariant, out var medium));
            static Color ColorOf(object? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
            Assert.NotEqual(ColorOf(high), ColorOf(medium));
            // Resolved where the pop-up resolves them: under the carousel.
            ((Avalonia.Controls.ISetLogicalParent)tip).SetParent(c);
            try
            {
                Assert.Equal(ColorOf(high), ColorOf(lines[0].Foreground));
                Assert.Equal(ColorOf(medium), ColorOf(lines[1].Foreground));
                Assert.Equal(ColorOf(medium), ColorOf(lines[2].Foreground));
            }
            finally { ((Avalonia.Controls.ISetLogicalParent)tip).SetParent(null); }
        }
        finally { w.Close(); }
    }

    // ── Lyrics page ─────────────────────────────────────────────────────────────

    private sealed class StubLrcLib : ILrcLibService
    {
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
        public Task<List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default)
            => Task.FromResult(new List<LrcLibResult>());
    }

    private sealed class StubNetEase : INetEaseService
    {
        public Task<LrcLibResult?> SearchLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
    }

    private static async Task PumpAsync(int ms = 700)
    {
        var deadline = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < deadline)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(8);
        }
    }

    internal static (LyricsView View, Window Win, LyricsViewModel Vm) MountLyrics(string genres, double width, double height, double scale, bool withLyrics = true)
    {
        UiScale.SetFactor(scale);
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(player, new StubLrcLib(), new StubNetEase(), new MetadataService(),
            new TestPersistenceService(), new FakeLibraryService())
        {
            ExtraLyricsSources = Array.Empty<Services.Lyrics.OnlineLyricsSource>(),
        };
        player.CurrentTrack = new Track
        {
            Title = "House of Balloons / Glass Table Girls", Artist = "The Weeknd", Album = "Trilogy",
            Genre = genres, Year = 2012, TrackCount = 30, Duration = TimeSpan.FromSeconds(200),
            FilePath = Path.Combine(Path.GetTempPath(), $"noctis-genre-{Guid.NewGuid():N}.flac"),
            Codec = "FLAC", SampleRate = 44100, BitsPerSample = 16, SourceType = SourceType.Local,
        };
        player.IsLyricsPageActive = true;
        var view = new LyricsView { DataContext = vm };
        var win = new Window
        {
            Width = width, Height = height, Content = view,
            Background = new SolidColorBrush(Color.Parse("#141414")),
            FontFamily = new FontFamily("fonts:Inter#Inter"),
        };
        win.Show();
        return (view, win, vm);
    }

    private static async Task SettleLyricsAsync(LyricsViewModel vm, bool withLyrics)
    {
        for (var i = 0; i < 40 && !vm.ShowSearchButton; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        await PumpAsync(300);
        if (withLyrics)
        {
            vm.ShowSearchButton = false;
            vm.LyricLines.Add(new LyricLine { Text = "I'm just tryna make some room", Timestamp = TimeSpan.FromSeconds(1) });
            vm.LyricLines.Add(new LyricLine { Text = "Bring the girls, bring the girls", Timestamp = TimeSpan.FromSeconds(5) });
        }
        await PumpAsync();
    }

    private static Control LyricsBadge(LyricsView view) =>
        view.FindControl<Control>("MetadataRow")!.GetVisualDescendants().OfType<StackPanel>()
            .First(p => p.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Any());

    [AvaloniaTheory]
    [InlineData(FiveGenres, 1.0)]
    [InlineData(TenGenres, 1.0)]
    [InlineData(TenGenres, 1.5)]
    [InlineData(TenGenres, 2.0)]
    public async Task LyricsPage_ManyGenres_KeepYearTracksAndBadgeInView(string genres, double scale)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var (view, win, vm) = MountLyrics(genres, 1366, 768, scale);
        try
        {
            await SettleLyricsAsync(vm, withLyrics: true);
            var facts = view.FindControl<TextBlock>("MetadataFacts")!;
            Assert.Contains("2012", facts.Text);
            AssertFullyVisible(facts, win, "year · tracks");
            AssertFullyVisible(LyricsBadge(view), win, "Lossless badge");
            // Inside the cover's column (wide mode: the left half; narrow: the page).
            var stack = Drawn(view.FindControl<StackPanel>("LeftContentStack")!, win);
            Assert.True(Drawn(LyricsBadge(view), win).Right <= stack.Right + 0.5, "badge past the cover column");
            // The genres scroll in what is left, never over the facts; still one link per genre.
            var genresBox = view.FindControl<MarqueeTextBlock>("GenreMarquee")!;
            Assert.True(VisiblePart(genresBox, win).Right <= Drawn(facts, win).Left + 0.5);
            Assert.True(genresBox.IsScrolling);
            var links = genresBox.GetVisualDescendants().OfType<Button>().Where(b => b.IsVisible).ToList();
            Assert.Equal(Track.SplitGenres(genres).Length, links.Count(b => ReferenceEquals(b.FindAncestorOfType<ItemsControl>(), genresBox.ItemsRow)));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task LyricsPage_FewGenres_OneCentredLine_NoScrolling()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var (view, win, vm) = MountLyrics(TwoGenres, 1366, 768, 1.0);
        try
        {
            await SettleLyricsAsync(vm, withLyrics: true);
            var genresBox = view.FindControl<MarqueeTextBlock>("GenreMarquee")!;
            Assert.False(genresBox.IsScrolling);
            AssertFullyVisible(genresBox, win, "genres");
            var row = Drawn(view.FindControl<Control>("MetadataRow")!, win);
            var stack = Drawn(view.FindControl<StackPanel>("LeftContentStack")!, win);
            Assert.True(Math.Abs(stack.Center.X - row.Center.X) <= 1, $"row centre {row.Center.X} vs column {stack.Center.X}");
        }
        finally { win.Close(); }
    }

    // ── The marquee's items mode ────────────────────────────────────────────────

    private static (Window Win, MarqueeTextBlock M, List<string> Clicked) MountItems(string genres, double width)
    {
        var clicked = new List<string>();
        var cmd = new CommunityToolkit.Mvvm.Input.RelayCommand<string>(g => clicked.Add(g!));
        var m = new MarqueeTextBlock
        {
            ItemsSource = Track.SplitGenres(genres),
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((g, _) =>
                new Button { Content = g, Command = cmd, CommandParameter = g, Padding = new Thickness(0), Margin = new Thickness(0, 0, 8, 0) }),
            MaxDisplayWidth = 10000, IsLyricsPage = true, IsForArtist = true,
        };
        var host = new Border { Width = width, Height = 40, Child = m, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        var win = new Window { Width = width + 40, Height = 80, Content = host };
        win.Show();
        ArtistOverviewShotsTests.Pump(60);
        return (win, m, clicked);
    }

    private static List<Button> Links(ItemsControl row) => row.GetVisualDescendants().OfType<Button>().ToList();

    private static ItemsControl CopyRow(MarqueeTextBlock m) =>
        (ItemsControl)typeof(MarqueeTextBlock).GetField("_itemsCopy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(m)!;

    [AvaloniaFact]
    public void Items_ThatDoNotFit_ScrollWithALoopCopy_AndStayClickableWhileMoving()
    {
        var saved = MarqueeTextBlock.GlobalLyricsArtistScrollEnabled;
        MarqueeTextBlock.GlobalLyricsArtistScrollEnabled = true;
        var (win, m, clicked) = MountItems(TenGenres, 200);
        try
        {
            Assert.True(m.IsScrolling);
            Assert.Equal(200, m.Bounds.Width, 0);
            var copy = CopyRow(m);
            Assert.True(copy.IsVisible);
            Assert.Equal(10, Links(copy).Count);
            Assert.Equal(m.ItemsRow!.Bounds.Right + MarqueeTextBlock.LoopGap, copy.Bounds.X, 1.0);

            // A lap moves the row and its links with it: the pointer finds the link where it is drawn.
            typeof(MarqueeTextBlock).GetField("_isRunning", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(m, true);
            typeof(MarqueeTextBlock).GetField("_lastFrameTimestamp", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(m, System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency / 20);
            typeof(MarqueeTextBlock).GetMethod("OnFrame", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(m, new object[] { TimeSpan.Zero });
            win.UpdateLayout();
            var second = Links(m.ItemsRow!)[1];
            var at = second.TranslatePoint(new Point(second.Bounds.Width / 2, second.Bounds.Height / 2), win)!.Value;
            Assert.True(at.X < 200, $"second link drawn at {at.X}");
            var hit = win.InputHitTest(at) as Visual;
            Assert.Same(second, hit as Button ?? hit?.FindAncestorOfType<Button>());
            second.Command!.Execute(second.CommandParameter);
            Assert.Equal(new[] { "Contemporary R&B" }, clicked);
        }
        finally { win.Close(); MarqueeTextBlock.GlobalLyricsArtistScrollEnabled = saved; }
    }

    [AvaloniaFact]
    public void Items_ThatFit_DoNotScroll_AndBuildNoCopy()
    {
        var (win, m, _) = MountItems(TwoGenres, 400);
        try
        {
            Assert.False(m.IsScrolling);
            Assert.Equal(2, Links(m.ItemsRow!).Count);
            Assert.Empty(Links(CopyRow(m)));
            Assert.Null(m.GetVisualDescendants().OfType<Border>().First().OpacityMask);
        }
        finally { win.Close(); }
    }

    /// <summary>Settings > Lyrics Page > Animate long artist and album names off: the row stays
    /// still, cut at the edge with the fade a scrolling one wears (items cannot end in "…").</summary>
    [AvaloniaFact]
    public void Items_WithScrollingOff_StayStill_FadedAtTheEdge()
    {
        var saved = MarqueeTextBlock.GlobalLyricsArtistScrollEnabled;
        MarqueeTextBlock.GlobalLyricsArtistScrollEnabled = false;
        var (win, m, _) = MountItems(TenGenres, 200);
        try
        {
            Assert.False(m.IsScrolling);
            Assert.Empty(Links(CopyRow(m)));
            Assert.NotNull(m.GetVisualDescendants().OfType<Border>().First().OpacityMask);
            // Turned on again: it scrolls without a text change.
            MarqueeTextBlock.GlobalLyricsArtistScrollEnabled = true;
            MarqueeTextBlock.NotifyGlobalSettingsChanged();
            ArtistOverviewShotsTests.Pump(60);
            Assert.True(m.IsScrolling);
        }
        finally { win.Close(); MarqueeTextBlock.GlobalLyricsArtistScrollEnabled = saved; }
    }

    // ── Album page header ───────────────────────────────────────────────────────

    private static (AlbumDetailView View, Window Win, AlbumDetailViewModel Vm) MountAlbumPage(string genres, double width, double scale)
    {
        UiScale.SetFactor(scale);
        var lib = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var vm = new AlbumDetailViewModel(MakeAlbum(genres), player, persistence, lib, new SidebarViewModel(persistence, lib),
            new AlbumAddSongs282Tests.AlbumPageLastFm());
        var view = new AlbumDetailView { DataContext = vm };
        var win = new Window
        {
            Width = width, Height = 560 * scale, Content = view,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            Background = new SolidColorBrush(Color.Parse("#141414")),
        };
        win.Show();
        ArtistOverviewShotsTests.Pump(400);
        return (view, win, vm);
    }

    private static Border AlbumPageBadge(AlbumDetailView view) =>
        view.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("quality-pill"));

    [AvaloniaTheory]
    [InlineData(1366 - 240, 1.0)]
    [InlineData(1366 - 240, 1.5)]
    [InlineData(1920 - 86, 2.0)]
    [InlineData(780 - 86, 1.0)]
    public void AlbumPage_ManyGenres_KeepTheFactsAndBadgeOnThePage(double width, double scale)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        var (view, win, vm) = MountAlbumPage(TenGenres, width, scale);
        try
        {
            var badge = AlbumPageBadge(view);
            AssertFullyVisible(badge, win, "quality badge");
            var genres = badge.FindAncestorOfType<DockPanel>()!.Children.OfType<MarqueeTextBlock>().Single();
            Assert.True(genres.IsEffectivelyVisible);
            Assert.True(VisiblePart(genres, win).Right <= Drawn(badge, win).Left);
            // Still one link per genre, each opening it (GitHub #220).
            var links = genres.ItemsRow!.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(Track.SplitGenres(TenGenres), links.Select(b => (string)b.CommandParameter!));
            Assert.All(links, b => Assert.Same(vm.OpenGenreCommand, b.Command));
        }
        finally { win.Close(); vm.Dispose(); }
    }

    [AvaloniaFact]
    public void AlbumPage_FewGenres_OneLineAsBefore()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        var (view, win, vm) = MountAlbumPage(TwoGenres, 1366 - 240, 1.0);
        try
        {
            var badge = AlbumPageBadge(view);
            var genres = badge.FindAncestorOfType<DockPanel>()!.Children.OfType<MarqueeTextBlock>().Single();
            Assert.False(genres.IsScrolling);
            AssertFullyVisible(genres, win, "genres");
            AssertFullyVisible(badge, win, "quality badge");
        }
        finally { win.Close(); vm.Dispose(); }
    }

    // ── Pictures ────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_GENRE_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        foreach (var (name, genres, scale) in new[]
                 {
                     ("carousel 10 genres 100", TenGenres, 1.0), ("carousel 10 genres 150", TenGenres, 1.5),
                     ("carousel 10 genres 200", TenGenres, 2.0), ("carousel 2 genres 100", TwoGenres, 1.0),
                 })
        {
            var (c, w) = ShowCarousel(MakeAlbum(genres), 1366 - 240, 600, scale);
            try
            {
                var full = Path.Combine(dir, $"{name}.png");
                w.CaptureRenderedFrame()!.Save(full);
                _o.WriteLine(full);
            }
            finally { w.Close(); UiScale.SetFactor(1.0); }
        }
        foreach (var (name, genres, scale, width) in new[]
                 {
                     ("lyrics 5 genres 100", FiveGenres, 1.0, 1366), ("lyrics 10 genres 100", TenGenres, 1.0, 1366),
                     ("lyrics 10 genres 150", TenGenres, 1.5, 1366), ("lyrics 10 genres 200", TenGenres, 2.0, 1366),
                     ("lyrics 10 genres narrow", TenGenres, 1.0, 820), ("lyrics 2 genres 100", TwoGenres, 1.0, 1366),
                 })
        {
            var (view, win, vm) = MountLyrics(genres, width, 768, scale);
            try
            {
                await SettleLyricsAsync(vm, withLyrics: true);
                var full = Path.Combine(dir, $"{name}.png");
                win.CaptureRenderedFrame()!.Save(full);
                _o.WriteLine(full);
            }
            finally { win.Close(); UiScale.SetFactor(1.0); }
        }
        AddToPlaylistDialogTests.EnsureAppStyles();
        foreach (var (name, genres, scale, width) in new[]
                 {
                     ("album page 10 genres 100", TenGenres, 1.0, 1366 - 240), ("album page 10 genres 150", TenGenres, 1.5, 1366 - 240),
                     ("album page 10 genres 200", TenGenres, 2.0, 1920 - 86), ("album page 10 genres narrow", TenGenres, 1.0, 780 - 86),
                     ("album page 2 genres 100", TwoGenres, 1.0, 1366 - 240),
                 })
        {
            var (_, win, vm) = MountAlbumPage(genres, width, scale);
            try
            {
                var full = Path.Combine(dir, $"{name}.png");
                win.CaptureRenderedFrame()!.Save(full);
                _o.WriteLine(full);
            }
            finally { win.Close(); vm.Dispose(); UiScale.SetFactor(1.0); }
        }
    }
}
