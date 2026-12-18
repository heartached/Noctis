using System.Reflection;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17: "make the animation when the sidebar opens and closes smoother and cleaner".
/// The real shell, its real sidebar (nav rows, Favorites, a folder with playlists, loose
/// playlists), opened and closed with Ctrl+B's toggle, sampled frame by frame.
/// </summary>
public class SidebarOpenCloseMotionTests
{
    private readonly ITestOutputHelper _o;
    public SidebarOpenCloseMotionTests(ITestOutputHelper o) => _o = o;

    private sealed class Library : TestPersistenceService
    {
        public required AppSettings Settings;
        public override Task<AppSettings> LoadSettingsAsync() => Task.FromResult(Settings);
        public override Task<List<Playlist>> LoadPlaylistsAsync() => Task.FromResult(new List<Playlist>
        {
            new() { Name = "Road trip", SidebarOrder = 0 },
            new() { Name = "Late night drives in the rain", Folder = "Moods", FolderOrder = 0, SidebarOrder = 1 },
            new() { Name = "Morning", Folder = "Moods", FolderOrder = 1, SidebarOrder = 1 },
            new() { Name = "سفر جاده‌ای", SidebarOrder = 2 },
            new() { Name = "Gym", SidebarOrder = 3 },
        });
    }

    /// <summary>Counts the page's layout passes (stands in for the Home page).</summary>
    private sealed class PageProbe : Control
    {
        public int Measures, Arranges;
        protected override Size MeasureOverride(Size availableSize) { Measures++; return default; }
        protected override Size ArrangeOverride(Size finalSize) { Arranges++; return finalSize; }
    }

    private sealed class Rig : IDisposable
    {
        public required MainWindow Window;
        public required MainWindowViewModel Vm;
        public required ServiceProvider Provider;
        public required IServiceProvider? Previous;
        public required PageProbe Page;
        public Border Rail => Window.FindControl<Border>("SidebarWrapper")!;
        public DockPanel Root => Window.FindControl<DockPanel>("RootPanel")!;
        public SidebarView Pane => Window.FindControl<SidebarView>("SidebarPane")!;

        public void Dispose()
        {
            if (Window.PlatformImpl != null) Window.Close();
            ArtistAboutSheetTests.Pump();
            App.Services = Previous!;
            Provider.Dispose();
        }

        public Rect InWindow(Visual v) =>
            v.TranslatePoint(default, Window) is { } at ? new(at, v.Bounds.Size) : new Rect(-1, -1, 0, 0);

        public ListBoxItem Row(string list, Func<object?, bool> pick) =>
            Pane.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == list)
                .GetVisualDescendants().OfType<ListBoxItem>().First(i => pick(i.DataContext));

        public ListBoxItem Home => Row("NavList", d => d is NavItem { Key: "home" });
        public ListBoxItem Member => Row("PlaylistList", d => d is PlaylistNavItem { IsInFolder: true, IsFolder: false });
        public ListBoxItem FirstPlaylist => Row("PlaylistList", _ => true);
        public ListBoxItem Favorites => Row("FavoritesList", _ => true);
        public Button Back => Pane.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("rail-action"));
        public Button Search => Pane.FindControl<Button>("SearchButton")!;
        public Panel PlaylistsFold => (Panel)PlaylistsHeader.GetVisualParent()!;

        /// <summary>The 28 px icon box of a rail button.</summary>
        public Control Icon(Button b) => b.GetVisualDescendants().OfType<Control>()
            .First(c => c.Width == 28 && c.Height == 28);

        /// <summary>A row's right end as drawn: its clip, else its box.</summary>
        public double DrawnRight(Control row) =>
            InWindow(row).X + (row.Clip is { } clip ? clip.Bounds.Width : row.Bounds.Width);

        /// <summary>The opacity a label is drawn with inside its row.</summary>
        public static double DrawnOpacity(Visual label)
        {
            var o = 1.0;
            for (Visual? v = label; v != null && v is not ListBoxItem && v is not Button; v = v.GetVisualParent()) o *= v.Opacity;
            return o;
        }

        /// <summary>The rail's way from the icon rail (0) to open (1), from its animated width.</summary>
        public double Progress => Math.Clamp((Rail.Width - SidebarEdgePeek.RailWidth) / (OpenWidth - SidebarEdgePeek.RailWidth), 0, 1);
        public const double OpenWidth = SidebarWidthMetrics.Default;

        /// <summary>The 28 px icon / art box of a row (its first fixed 28-wide child).</summary>
        public Control Icon(ListBoxItem row) => row.GetVisualDescendants().OfType<Control>()
            .First(c => c.Width == 28 && c.Height == 28 && c.IsEffectivelyVisible);

        public TextBlock HomeLabel => Home.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Home");
        public TextBlock PlaylistsHeader => Pane.FindControl<TextBlock>("PlaylistsHeader")!;
    }

    private static Rig Start(AppSettings settings, Action<MainWindow>? beforeShow = null)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var services = new ServiceCollection();
        typeof(App).Assembly.GetType("Noctis.Program")!
            .GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        services.AddSingleton<IAudioPlayer>(new FakeAudioPlayer());
        services.AddSingleton<ILibraryService>(new FakeLibraryService());
        services.AddSingleton<IPersistenceService>(new Library { Settings = settings });
        var provider = services.BuildServiceProvider();
        var previous = App.Services;
        App.Services = provider;
        var vm = provider.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow(vm) { Width = 1400, Height = 900 };
        var page = new PageProbe();
        window.DataTemplates.Insert(0, new CachedViewLocator(new Dictionary<Type, Func<Control>>
        {
            [typeof(HomeViewModel)] = () => new Border(),
        }));
        // In the page's own grid, under the top bar: measured whenever the page area is.
        var grid = window.FindControl<DockPanel>("RootPanel")!.Children.OfType<Grid>().First();
        Grid.SetRow(page, 1);
        grid.Children.Add(page);
        beforeShow?.Invoke(window);
        window.Show();
        ArtistAboutSheetTests.PumpUntilStartedUp(window);
        ArtistAboutSheetTests.PumpFor(400);
        return new Rig { Window = window, Vm = vm, Provider = provider, Previous = previous, Page = page };
    }

    private static async Task Frame()
    {
        await Task.Delay(16);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private string Describe(Rig r, string tag)
    {
        var home = r.Home;
        var member = r.Member;
        return $"{tag}: rail {r.InWindow(r.Rail)} pane {r.InWindow(r.Pane)} home-row {r.InWindow(home)} home-icon {r.InWindow(r.Icon(home))}"
               + $" member-art {r.InWindow(r.Icon(member))} first-playlist {r.InWindow(r.FirstPlaylist)} member-row {r.InWindow(member)}"
               + $" page {r.InWindow(r.Page)} root-margin {r.Root.Margin.Left} header-visible {r.PlaylistsHeader.IsEffectivelyVisible}";
    }

    /// <summary>Prints what moves, frame by frame, through one open and one close.</summary>
    [AvaloniaFact]
    public async Task Probe_PrintsTheMotion()
    {
        using var r = Start(new AppSettings());
        _o.WriteLine(Describe(r, "collapsed"));
        foreach (var open in new[] { true, false })
        {
            var measures = r.Page.Measures;
            var homeLayout = r.HomeLabel.IsEffectivelyVisible ? r.HomeLabel.TextLayout : null;
            var relayouts = 0;
            var widths = new List<string>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            void Log(object? _, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == Layoutable.WidthProperty) widths.Add($"{sw.ElapsedMilliseconds}ms:{r.Rail.Width:0.0}");
            }
            r.Rail.PropertyChanged += Log;
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            sw.Restart();
            r.Vm.ToggleSidebarPinned();
            Dispatcher.UIThread.RunJobs();
            for (var f = 0; f < 22; f++)
            {
                var railRight = r.InWindow(r.Rail).Right;
                var label = r.HomeLabel;
                if (label.IsEffectivelyVisible)
                {
                    if (homeLayout != null && !ReferenceEquals(homeLayout, label.TextLayout)) relayouts++;
                    homeLayout = label.TextLayout;
                }
                var labelBox = label.IsEffectivelyVisible ? r.InWindow(label) : default;
                var home = r.InWindow(r.Home);
                _o.WriteLine($"{(open ? "open " : "close")} f{f,2} rail-w {r.Rail.Bounds.Width,6:0.0} home-icon-x {r.InWindow(r.Icon(r.Home)).X,5:0.0}"
                             + $" pill {home.X:0.0}..{home.Right:0.0} (rail right {railRight:0.0}) clip {(r.Home.Clip is null ? "-" : r.Home.Clip.Bounds.Width.ToString("0.0"))}"
                             + $" label {(label.IsEffectivelyVisible ? $"{labelBox.X:0}..{labelBox.Right:0} op {label.Opacity:0.00}" : "hidden")}"
                             + $" header {(r.PlaylistsHeader.IsEffectivelyVisible ? r.InWindow(r.PlaylistsHeader).Height.ToString("0.0") : "hidden")}"
                             + $" first-playlist-y {r.InWindow(r.FirstPlaylist).Y,6:0.0} member-art-x {r.InWindow(r.Icon(r.Member)).X,5:0.0}"
                             + $" fold {(r.PlaylistsHeader.GetVisualParent() as Control)?.Height:0.0}"
                             + $" page-x {((r.Root.RenderTransform as TranslateTransform)?.X ?? 0),7:0.0}");
                await Frame();
            }
            ArtistAboutSheetTests.PumpFor(300);
            r.Rail.PropertyChanged -= Log;
            _o.WriteLine("rail width changes: " + string.Join(" ", widths));
            _o.WriteLine($"page measures during the {(open ? "open" : "close")}: {r.Page.Measures - measures}, home label re-laid {relayouts}");
            _o.WriteLine(Describe(r, open ? "expanded" : "collapsed again"));
        }
    }

    // ── Before (base 3a6cf2644, measured by Probe_PrintsTheMotion): the end states must not change.

    private static void AssertCollapsedRest(Rig r)
    {
        Assert.Equal(new Rect(8, 8, 60, 774), r.InWindow(r.Rail));
        Assert.Equal(new Rect(14, 137, 48, 48), r.InWindow(r.Home));
        Assert.Equal(new Rect(24, 147, 28, 28), r.InWindow(r.Icon(r.Home)));
        Assert.Equal(new Rect(24, 755, 28, 28), r.InWindow(r.Icon(r.Member)));
        Assert.Equal(new Rect(14, 693, 48, 48), r.InWindow(r.FirstPlaylist));
        Assert.Equal(new Rect(14, 745, 48, 48), r.InWindow(r.Member));
        Assert.Equal(76, r.Root.Margin.Left);
        Assert.Equal(new Rect(76, 48, 1204, 752), r.InWindow(r.Page));
        Assert.False(r.PlaylistsHeader.IsEffectivelyVisible);
        AssertNothingLeftOver(r);
    }

    private static void AssertExpandedRest(Rig r)
    {
        Assert.Equal(new Rect(8, 8, 220, 774), r.InWindow(r.Rail));
        Assert.Equal(new Rect(14, 137, 208, 48), r.InWindow(r.Home));
        Assert.Equal(new Rect(24, 147, 28, 28), r.InWindow(r.Icon(r.Home)));
        Assert.Equal(new Rect(48, 777, 28, 28), r.InWindow(r.Icon(r.Member)));
        Assert.Equal(new Rect(14, 715, 208, 48), r.InWindow(r.FirstPlaylist));
        Assert.Equal(new Rect(14, 767, 208, 48), r.InWindow(r.Member));
        Assert.Equal(236, r.Root.Margin.Left);
        Assert.Equal(new Rect(236, 48, 1044, 752), r.InWindow(r.Page));
        Assert.True(r.PlaylistsHeader.IsEffectivelyVisible);
        Assert.Equal(1, Rig.DrawnOpacity(r.HomeLabel));
        AssertNothingLeftOver(r);
    }

    /// <summary>At rest nothing of the motion stays: no clip, fade, fold or shift.</summary>
    private static void AssertNothingLeftOver(Rig r)
    {
        foreach (var c in r.Pane.GetVisualDescendants().OfType<Control>())
        {
            if (c is ListBoxItem || c.Classes.Contains("rail-action") || c.Classes.Contains("rail-divider") || c.Classes.Contains("rail-fold"))
                Assert.Null(c.Clip);
            if (c.Classes.Contains("rail-label") || c.Classes.Contains("rail-fold"))
                Assert.Equal(1, c.Opacity);
            if (c.Classes.Contains("rail-fold"))
                Assert.Equal(default, c.Margin);
            if (c.Classes.Contains("rail-indent"))
                Assert.Null((c.GetVisualParent() as Visual)!.RenderTransform);
        }
        Assert.True(double.IsNaN(r.Pane.Width));
        Assert.Equal(0, (r.Root.RenderTransform as TranslateTransform)?.X ?? 0);
    }

    private sealed record Sample(double P, double RailRight, double HomeIcon, double FavIcon, double BackIcon, double SearchIcon,
        double MemberArt, double FirstPlaylistY, double HomePillRight, double DividerRight,
        double LabelOpacity, double LabelWidth, int LabelLines, double PageLeft);

    private static Sample Take(Rig r)
    {
        var label = r.HomeLabel;
        var divider = r.Pane.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("rail-divider"));
        return new Sample(r.Progress, r.InWindow(r.Rail).Right,
            r.InWindow(r.Icon(r.Home)).X, r.InWindow(r.Icon(r.Favorites)).X, r.InWindow(r.Icon(r.Back)).X, r.InWindow(r.Icon(r.Search)).X,
            r.InWindow(r.Icon(r.Member)).X, r.InWindow(r.FirstPlaylist).Y, r.DrawnRight(r.Home),
            r.DrawnRight(divider),
            label.IsEffectivelyVisible ? Rig.DrawnOpacity(label) : 0, label.Bounds.Width, label.IsEffectivelyVisible ? label.TextLayout.TextLines.Count : 1,
            r.InWindow(r.Root).X); // includes the page's slide (render transform)
    }

    /// <summary>Frames of one toggle, from the toggle until the rail settled.</summary>
    private static async Task<List<Sample>> Toggle(Rig r, Func<Rig, Task>? midway = null)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        r.Vm.ToggleSidebarPinned();
        Dispatcher.UIThread.RunJobs();
        r.Window.UpdateLayout(); // the layout pass the first frame is drawn after
        var frames = new List<Sample> { Take(r) };
        for (var f = 0; f < 40; f++)
        {
            await Frame();
            frames.Add(Take(r));
            if (f == 1 && midway != null) await midway(r);
        }
        ArtistAboutSheetTests.PumpFor(200);
        return frames;
    }

    /// <summary>Owner 12-17: the expanded and the collapsed sidebar (and the page beside it)
    /// end exactly where they did before the motion was reworked, pixel for pixel.</summary>
    [AvaloniaFact]
    public async Task EndStates_AreUnchanged_BothWays()
    {
        using var r = Start(new AppSettings());
        AssertCollapsedRest(r);
        await Toggle(r);
        AssertExpandedRest(r);
        await Toggle(r);
        AssertCollapsedRest(r);
    }

    /// <summary>Every frame of an open and a close follows the rail's own width: icons stay put,
    /// the pill and the dividers end where the rail's edge is, labels fade by the same measure
    /// and keep their layout, the PLAYLISTS heading folds and a folder's playlists slide.</summary>
    [AvaloniaFact]
    public async Task OpenAndClose_EveryPartFollowsTheRail()
    {
        using var r = Start(new AppSettings());
        var rest = Take(r);
        Assert.Equal(24, rest.HomeIcon);
        foreach (var opening in new[] { true, false })
        {
            var frames = await Toggle(r);
            var moving = frames.Where(f => f.RailRight > 68.5 && f.RailRight < 227.5).ToList();
            Assert.True(moving.Count >= 3, $"{(opening ? "open" : "close")}: only {moving.Count} frames in motion");
            double? labelWidth = null;
            foreach (var f in frames)
            {
                var at = $"{(opening ? "open" : "close")} p={f.P:0.00} rail right {f.RailRight:0.0}";
                // Icons: identical in both states and on every frame.
                Assert.True(new[] { f.HomeIcon, f.FavIcon, f.BackIcon, f.SearchIcon }.All(x => x == 24), $"{at}: icons {f}");
                // A folder's playlist: from the rail's column to its indent, on the rail's curve.
                Assert.True(Math.Abs(f.MemberArt - (24 + 24 * f.P)) < 1, $"{at}: member art {f.MemberArt}");
                // The playlists under the heading slide by the heading's height, not jump.
                Assert.True(Math.Abs(f.FirstPlaylistY - (693 + 22 * f.P)) < 1, $"{at}: first playlist y {f.FirstPlaylistY}");
                // The selected pill and the divider keep their inset from the rail's edge.
                Assert.True(Math.Abs(f.HomePillRight - (f.RailRight - 6)) < 0.6, $"{at}: pill right {f.HomePillRight}");
                Assert.True(Math.Abs(f.DividerRight - (f.RailRight - 8)) < 0.6, $"{at}: divider right {f.DividerRight}");
                // Labels: faded by the same measure, never re-trimmed, re-flowed or wrapped.
                if (f.P < 1 && f.P > 0)
                    Assert.True(Math.Abs(f.LabelOpacity - SidebarMotion.LabelFade(f.P)) < 0.08, $"{at}: label opacity {f.LabelOpacity}");
                if (f.P <= SidebarMotion.LabelFadeStart) Assert.True(f.LabelOpacity < 0.02, $"{at}: label shows {f.LabelOpacity}");
                Assert.Equal(1, f.LabelLines);
                if (f.LabelWidth > 0) Assert.Equal(labelWidth ??= f.LabelWidth, f.LabelWidth);
                // Pinned: the page's left edge rides 8 px right of the rail's.
                Assert.True(Math.Abs(f.PageLeft - (f.RailRight + 8)) < 1.5, $"{at}: page left {f.PageLeft}");
            }
        }
    }

    /// <summary>Toggling again mid-way turns around from where everything is drawn, and ends
    /// in the plain collapsed state.</summary>
    [AvaloniaFact]
    public async Task ToggleMidway_ReversesFromWhereItIs()
    {
        using var r = Start(new AppSettings());
        var turnedAt = 0.0;
        var frames = await Toggle(r, rig =>
        {
            turnedAt = rig.Rail.Width;
            rig.Vm.ToggleSidebarPinned();
            Dispatcher.UIThread.RunJobs();
            return Task.CompletedTask;
        });
        Assert.InRange(turnedAt, 61, 219);
        var rights = frames.Select(f => f.RailRight).ToList();
        var peak = rights.IndexOf(rights.Max());
        // Up to the turn, then only down: no jump back to either end.
        for (var i = 1; i <= peak; i++) Assert.True(rights[i] >= rights[i - 1] - 0.5, string.Join(" ", rights));
        for (var i = peak + 1; i < rights.Count; i++) Assert.True(rights[i] <= rights[i - 1] + 0.5, string.Join(" ", rights));
        Assert.True(rights.Max() < 227, "it turned before it was open");
        AssertCollapsedRest(r);
    }

    /// <summary>"Keep sidebar expanded" restored at start-up is laid out at once: no motion of
    /// the rail or the page while the app opens.</summary>
    [AvaloniaFact]
    public void Startup_RestoresThePinnedSidebar_WithoutMotion()
    {
        var widths = new List<double>();
        var slides = new List<double>();
        using var r = Start(new AppSettings { SidebarAlwaysExpanded = true }, w =>
        {
            var rail = w.FindControl<Border>("SidebarWrapper")!;
            rail.PropertyChanged += (_, e) => { if (e.Property == Layoutable.WidthProperty) widths.Add(rail.Width); };
            var t = (TranslateTransform)w.FindControl<DockPanel>("RootPanel")!.RenderTransform!;
            t.PropertyChanged += (_, e) => { if (e.Property == TranslateTransform.XProperty) slides.Add(t.X); };
        });
        Assert.All(widths, w => Assert.True(w is 60 or 220, "rail drawn at " + string.Join(", ", widths)));
        Assert.All(slides, x => Assert.Equal(0, x));
        AssertExpandedRest(r);
    }

    /// <summary>With reduced motion the toggle lands in one go.</summary>
    [AvaloniaFact]
    public void ReducedMotion_SwitchesAtOnce()
    {
        using var r = Start(new AppSettings());
        Noctis.Controls.TransportGlyph.SetReduceMotion(r.Window, true);
        r.Vm.ToggleSidebarPinned();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(220, r.Rail.Width);
        Assert.Equal(0, (r.Root.RenderTransform as TranslateTransform)?.X ?? 0);
        ArtistAboutSheetTests.Pump();
        AssertExpandedRest(r);
    }

    /// <summary>One duration and one curve for the rail and the page beside it.</summary>
    [AvaloniaFact]
    public void RailAndPage_ShareOneDurationAndCurve()
    {
        using var r = Start(new AppSettings());
        r.Vm.ToggleSidebarPinned();
        Dispatcher.UIThread.RunJobs();
        var rail = r.Rail.Transitions!.OfType<DoubleTransition>().Single(t => t.Property == Layoutable.WidthProperty);
        var page = ((TranslateTransform)r.Root.RenderTransform!).Transitions!.OfType<DoubleTransition>().Single();
        Assert.Equal(SidebarMotion.Duration, rail.Duration);
        Assert.Equal(SidebarMotion.Duration, page.Duration);
        Assert.Same(SidebarMotion.Ease, rail.Easing);
        Assert.Same(SidebarMotion.Ease, page.Easing);
        Assert.InRange(SidebarMotion.Duration.TotalMilliseconds, 220, 260);
    }

    /// <summary>"Hide sidebar until hover" with hover expand: the rail peeking in from the edge
    /// keeps its icons still and fades the labels in by the same measure, then leaves nothing.</summary>
    [AvaloniaFact]
    public async Task Peek_KeepsIconsStill_AndFadesLabels()
    {
        using var r = Start(new AppSettings { SidebarAutoHide = true, SidebarHoverExpand = true });
        Assert.False(r.Rail.IsVisible);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        r.Window.MouseMove(new Point(2, 400));
        Dispatcher.UIThread.RunJobs();
        var seen = 0;
        for (var f = 0; f < 30; f++)
        {
            await Frame();
            if (!r.Rail.IsVisible || r.Rail.Width <= 0) continue;
            Assert.Equal(24, r.InWindow(r.Icon(r.Home)).X);
            var p = r.Progress;
            if (p > 0 && p < 1)
            {
                seen++;
                Assert.True(Math.Abs(Rig.DrawnOpacity(r.HomeLabel) - SidebarMotion.LabelFade(p)) < 0.08, $"p={p:0.00} op {Rig.DrawnOpacity(r.HomeLabel)}");
            }
        }
        Assert.True(seen >= 2, $"only {seen} frames in motion");
        Assert.Equal(220, r.Rail.Width);
        Assert.Equal(1, Rig.DrawnOpacity(r.HomeLabel));
        r.Window.MouseMove(new Point(900, 400));
        ArtistAboutSheetTests.PumpFor(900);
        Assert.False(r.Rail.IsVisible);
        AssertNothingLeftOver(r);
    }

    /// <summary>Loose playlists further down (scrolled into view), one with a Persian name laid
    /// out right to left: their art stays put and their names keep one line and one width.</summary>
    [AvaloniaFact]
    public async Task ScrolledPlaylists_KeepArtStill_AndNamesOnOneLine()
    {
        using var r = Start(new AppSettings());
        var scroller = r.Pane.FindControl<ScrollViewer>("NavScroller")!;
        foreach (var opening in new[] { true, false })
        {
            scroller.Offset = new Vector(0, 10000);
            ArtistAboutSheetTests.Pump();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            r.Vm.ToggleSidebarPinned();
            Dispatcher.UIThread.RunJobs();
            var widths = new Dictionary<string, double>();
            var moving = 0;
            for (var f = 0; f < 30; f++)
            {
                await Frame();
                if (r.Progress is > 0 and < 1) moving++;
                foreach (var name in new[] { "Road trip", "سفر" })
                {
                    var row = r.Row("PlaylistList", d => d is PlaylistNavItem pn && pn.Label.Contains(name));
                    Assert.Equal(24, r.InWindow(r.Icon(row)).X);
                    var label = row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.Contains(name) == true);
                    if (!label.IsEffectivelyVisible) continue;
                    Assert.Equal(1, label.TextLayout.TextLines.Count);
                    Assert.Equal(widths.TryGetValue(name, out var w0) ? w0 : widths[name] = label.Bounds.Width, label.Bounds.Width);
                }
            }
            Assert.True(moving >= 2, $"{(opening ? "open" : "close")}: only {moving} frames in motion");
            ArtistAboutSheetTests.PumpFor(200);
        }
        scroller.Offset = default;
        ArtistAboutSheetTests.Pump();
        AssertCollapsedRest(r);
    }

    /// <summary>Prints what one frame of the sidebar's own work costs (the walk over its
    /// visuals that sets clips, fades and folds).</summary>
    [AvaloniaFact]
    public void Probe_PrintsTheCostOfAFrame()
    {
        using var r = Start(new AppSettings());
        var motion = (SidebarMotion)typeof(MainWindow).GetField("_sidebarMotion", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(r.Window)!;
        r.Vm.ToggleSidebarPinned();
        Dispatcher.UIThread.RunJobs();
        r.Window.UpdateLayout();
        var visuals = r.Pane.GetVisualDescendants().Count();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 100; i++) motion.Reveal(60 + i % 160);
        sw.Stop();
        _o.WriteLine($"sidebar visuals {visuals}, one frame's reveal {sw.Elapsed.TotalMilliseconds / 100:0.000} ms");
        ArtistAboutSheetTests.PumpFor(500);
    }
}
