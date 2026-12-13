using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-13 UI / theme batch: measured fixes for reported Light-theme, contrast and layout bugs.
/// </summary>
public class UiBatch1213Tests
{
    private static Noctis.App? s_app;

    private static Noctis.App RealApp()
    {
        if (s_app == null)
        {
            var app = new Noctis.App();
            app.Initialize();
            s_app = app;
        }
        return s_app;
    }

    public static IEnumerable<object[]> BuiltInThemes() => new[]
    {
        Noctis.App.ThemeGray, Noctis.App.ThemeDark, Noctis.App.ThemeMidnight,
        Noctis.App.ThemeLight, Noctis.App.ThemeInk, Noctis.App.ThemeSmoke,
    }.Select(t => new object[] { t });

    /// <summary>A resolved colour with a brush's Opacity folded into its alpha (gradients: the
    /// mid-point of their stops, as ThemeContrastTests reads them).</summary>
    private static Color R(Noctis.App app, string key)
    {
        Assert.True(app.TryGetResource(key, app.ActualThemeVariant, out var v), $"missing {key}");
        return v switch
        {
            Color c => c,
            ISolidColorBrush b => Color.FromArgb((byte)Math.Round(b.Color.A * b.Opacity), b.Color.R, b.Color.G, b.Color.B),
            IGradientBrush g => Color.FromRgb((byte)g.GradientStops.Average(x => x.Color.R),
                (byte)g.GradientStops.Average(x => x.Color.G), (byte)g.GradientStops.Average(x => x.Color.B)),
            _ => throw new Xunit.Sdk.XunitException($"{key} is a {v?.GetType().Name}"),
        };
    }

    private static Color Over(Color top, Color under) => ViewThemeVisibilityTests.Over(top, under);
    private static double Contrast(Color a, Color b) => ViewThemeVisibilityTests.Contrast(a, b);

    private static Color Page(Noctis.App app) =>
        Over(R(app, "AppMainBackground"), Over(R(app, "AppWindowBackgroundBrush"), Colors.Black));

    // ── 4. Destructive labels ──────────────────────────────────────────────────────────────

    /// <summary>Red "Remove"-style labels (MenuItem.danger, Button.danger-ghost-pill, the plugin
    /// page's uninstall row) clear 4.5:1 on every surface they are drawn on, on every built-in
    /// theme. The raw #E74856 measured 2.92 (Light, a hovered menu row) to 4.79 (Gray menu).</summary>
    [AvaloniaTheory]
    [MemberData(nameof(BuiltInThemes))]
    public void DangerText_ClearsAA_OnPageMenusAndCards(string theme)
    {
        var app = RealApp();
        app.SetAccent("#E74856");
        app.SetTheme(theme);
        var window = Over(R(app, "AppWindowBackgroundBrush"), Colors.Black);
        var page = Over(R(app, "AppMainBackground"), window);
        var sidebar = Over(R(app, "AppSidebarBackground"), window);
        var surfaces = new (string Name, Color Color)[]
        {
            ("page", page),
            ("menu", sidebar),
            ("hovered danger menu row", Over(R(app, "MenuV2DangerHoverBrush"), sidebar)),
            ("settings card", Over(R(app, "SystemControlBackgroundListLowBrush"), page)),
            ("pop-up card", Over(R(app, "SystemControlBackgroundAltHighBrush"), Colors.Black)),
        };
        var red = R(app, "DangerTextBrush");
        var failures = surfaces
            .Select(s => (s.Name, Ratio: Contrast(red, s.Color)))
            .Where(x => x.Ratio < 4.5)
            .Select(x => $"{x.Name}: {x.Ratio:F2}")
            .ToList();
        Assert.True(failures.Count == 0, $"{theme} DangerTextBrush {red}: " + string.Join(", ", failures));
    }

    [Theory]
    [InlineData("src/Noctis.UI/Assets/Styles.axaml", "Selector=\"MenuItem.danger\"")]
    [InlineData("src/Noctis.UI/Assets/Styles.axaml", "Selector=\"MenuItem.danger:pointerover /template/ ContentPresenter#PART_HeaderPresenter\"")]
    [InlineData("src/Noctis.UI/Assets/Styles.axaml", "Selector=\"Button.danger-ghost-pill\"")]
    [InlineData("src/Noctis.UI/Assets/Styles.axaml", "Selector=\"Border.now-playing MenuItem.danger :is(TextBlock)\"")]
    [InlineData("src/Noctis/Views/SettingsView.axaml", "Selector=\"Button.plugin-danger-row\"")]
    public void DangerLabels_UseTheThemedDangerBrush(string file, string anchor) =>
        Assert.Equal("{DynamicResource DangerTextBrush}", ViewThemeVisibilityTests.ReadValue(file, anchor, "Foreground"));

    // ── 5. Queue icons with a very dark custom accent ──────────────────────────────────────

    /// <summary>Lit Shuffle / Repeat / Show Played glyphs in the Queue page and the queue drawer
    /// with near-black custom accents on the dark themes: the readable accent they now take
    /// clears 3:1 (the graphics floor) where the raw accent did not.</summary>
    [AvaloniaTheory]
    [InlineData("#101820")]
    [InlineData("#1F2A7A")]
    [InlineData("#2A0A12")]
    public void QueueIcons_DarkAccent_StayVisibleOnDarkThemes(string accent)
    {
        var app = RealApp();
        var failures = new List<string>();
        var rawUnder = 0;
        try
        {
            foreach (var theme in new[] { Noctis.App.ThemeGray, Noctis.App.ThemeDark, Noctis.App.ThemeMidnight, Noctis.App.ThemeInk, Noctis.App.ThemeSmoke })
            {
                app.SetAccent(accent);
                app.SetTheme(theme);
                var page = Page(app);
                var drawer = Over(R(app, "QueueDrawerBackground"), page);
                var raw = Color.Parse(accent);
                var pageIcon = Contrast(R(app, "AccentTextExactBrush"), page);
                var drawerIcon = Contrast(R(app, "IslandIconAccent"), drawer);
                if (pageIcon < 3.0) failures.Add($"{theme} Queue page icon {pageIcon:F2} (raw {Contrast(raw, page):F2})");
                if (drawerIcon < 3.0) failures.Add($"{theme} queue drawer icon {drawerIcon:F2} (raw {Contrast(raw, drawer):F2})");
                if (Contrast(raw, page) < 3.0) rawUnder++;
                if (Contrast(raw, drawer) < 3.0) rawUnder++;
            }
        }
        finally
        {
            app.SetAccent("#E74856");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.True(rawUnder > 0, "the raw accent read on every surface: the case proves nothing");
    }

    [Theory]
    [InlineData("src/Noctis/Views/QueueView.axaml", "Data=\"{StaticResource ShuffleIcon}\" Width=\"15\" Height=\"15\"@2", "{DynamicResource AccentTextExactBrush}")]
    [InlineData("src/Noctis/Views/QueueView.axaml", "Data=\"{StaticResource RepeatAllIcon}\" Width=\"15\" Height=\"15\"@2", "{DynamicResource AccentTextExactBrush}")]
    [InlineData("src/Noctis/Views/QueueView.axaml", "Data=\"{StaticResource RepeatOneIcon}\" Width=\"15\" Height=\"15\"", "{DynamicResource AccentTextExactBrush}")]
    [InlineData("src/Noctis/Views/MainWindow.axaml", "Data=\"{StaticResource MenuLineHistory}\" Width=\"14\" Height=\"14\"@2", "{DynamicResource IslandIconAccent}")]
    [InlineData("src/Noctis/Views/MainWindow.axaml", "Data=\"{StaticResource RepeatAllIcon}\" Width=\"13\" Height=\"13\"@2", "{DynamicResource IslandIconAccent}")]
    [InlineData("src/Noctis/Views/MainWindow.axaml", "Data=\"{StaticResource RepeatOneIcon}\" Width=\"13\" Height=\"13\"", "{DynamicResource IslandIconAccent}")]
    public void QueueIcons_UseTheReadableAccent(string file, string anchor, string expected) =>
        Assert.Equal(expected, ViewThemeVisibilityTests.ReadValue(file, anchor, "Foreground"));

    // ── 1. Visualizer without a cover on Light ─────────────────────────────────────────────

    private static Color BrushColor(IBrush? b) => b is ISolidColorBrush s
        ? Color.FromArgb((byte)Math.Round(s.Color.A * s.Opacity), s.Color.R, s.Color.G, s.Color.B)
        : throw new Xunit.Sdk.XunitException($"not a solid brush: {b}");

    /// <summary>No cover: on Light the scrim alone over the white page was a #595959 slab and
    /// "NOW PLAYING" (#66FFFFFF) read 2.5:1 on it. A dark stage now lies under the scrim on the
    /// Light variant only, so the empty page is the Gray theme's (the label 3.8:1, as on Gray);
    /// on the dark variant the stage is transparent (the theme's own page, unchanged).</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Visualizer_NoCover_IsADarkStageOnEveryVariant(bool light)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var player = new Noctis.ViewModels.PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var settings = new Noctis.ViewModels.SettingsViewModel(new Noctis.Services.PersistenceService(root), new FakeLibraryService(), new FakeHistoryLog());
        var view = new Noctis.Views.VisualizerView { DataContext = new Noctis.ViewModels.VisualizerViewModel(player, settings) };
        var window = new Avalonia.Controls.Window
        {
            Width = 1100, Height = 700, Content = view,
            RequestedThemeVariant = light ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark,
        };
        window.Show();
        try
        {
            ArtistAboutSheetTests.Pump();
            Assert.Null(player.AlbumArt);
            var stage = view.FindControl<Avalonia.Controls.Shapes.Rectangle>("NoCoverStage")!;
            var scrim = view.FindControl<Avalonia.Controls.Shapes.Rectangle>("BackdropScrim")!;
            Assert.True(stage.IsVisible);
            var page = BrushColor(view.Background);
            var before = Over(BrushColor(scrim.Fill), page);
            var after = Over(BrushColor(scrim.Fill), Over(BrushColor(stage.Fill), page));
            var label = Color.Parse("#66FFFFFF");
            var labelBefore = Contrast(Over(label, before), before);
            var labelAfter = Contrast(Over(label, after), after);
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13_measure.txt"),
                $"visualizer light={light}: page {page} backdrop before {before} after {after}; NOW PLAYING {labelBefore:F2} -> {labelAfter:F2}\n");
            if (light)
            {
                Assert.Equal(Color.Parse("#0D0D0D"), after);
                Assert.True(labelAfter >= 3.7, $"NOW PLAYING {labelAfter:F2}");
                Assert.True(Contrast(Colors.White, after) >= 4.5);
            }
            else
            {
                Assert.Equal(before, after); // dark themes unchanged
            }
        }
        finally
        {
            window.Close();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ── 3. Idle "Nothing playing" pill ─────────────────────────────────────────────────────

    /// <summary>The idle pill's label against what the pill shows, on Light and on Gray, at the
    /// default Glass Opacity. Before: #F0F0F0 at Opacity 0.6 on the Light pill (#A6A6A6).</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void IdlePill_NothingPlaying_ReadsAt45(bool light)
    {
        var persistence = new LyricsPanelDockTests.MemorySettingsPersistence();
        using var b = LyricsPanelDockTests.Start(persistence, 1366, 768,
            light ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark);
        b.Vm.Settings.PlaybackBarShowIdlePill = true; // Settings › Player bar, off by default
        ArtistAboutSheetTests.PumpUntil(() => b.Vm.IsIdleIslandVisible);
        Assert.True(b.Vm.IsIdleIslandVisible);
        b.Window.UpdateIdleIslandSurface();
        ArtistAboutSheetTests.Pump();
        var label = b.Window.FindControl<Avalonia.Controls.TextBlock>("IdleIslandLabel")!;
        Assert.True(label.IsEffectivelyVisible);
        var surface = b.Window.IdleIslandSurfaceColor!.Value;
        var fg = Over(BrushColor(label.Foreground), surface);
        var ratio = Contrast(fg, surface) ;
        var oldFg = Color.FromArgb((byte)Math.Round(0.6 * 255), 0xF0, 0xF0, 0xF0);
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13_measure.txt"),
            $"idle pill light={light}: surface {surface} label {label.Foreground} {ratio:F2} (old #F0F0F0 @0.6: {Contrast(Over(oldFg, surface), surface):F2})\n");
        Assert.True(label.Opacity == 1);
        Assert.True(ratio >= 4.5, $"{ratio:F2}");
    }

    // ── 2. Album page header hover fills ───────────────────────────────────────────────────

    /// <summary>The header links' hover wash (artist / genre links, the description, the quality
    /// badge) on the plain Light page and on a light cover's tint: visibly there (1.1:1, the
    /// floor ViewThemeVisibilityTests holds fills to). The old #22FFFFFF was 1.00:1 on white.</summary>
    [AvaloniaFact]
    public void AlbumHeader_HoverWash_ShowsOnLightPages()
    {
        var app = Avalonia.Application.Current!;
        var was = app.RequestedThemeVariant;
        try
        {
            app.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
            var lib = new FakeLibraryService();
            var persistence = new TestPersistenceService();
            var album = new Noctis.Models.Album { Id = Guid.NewGuid(), Name = "A", Artist = "B", Tracks = new List<Noctis.Models.Track>() };
            var player = new Noctis.ViewModels.PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
            var vm = new Noctis.ViewModels.AlbumDetailViewModel(album, player, persistence, lib,
                new Noctis.ViewModels.SidebarViewModel(persistence, lib), new RebuildKeepsScroll223Tests.NoLastFm(), null);
            var oldWash = Color.Parse("#22FFFFFF");

            vm.ApplyTint(null); // the plain Light page (white)
            var white = Colors.White;
            var plain = Contrast(Over(BrushColor(vm.PageHoverBrush), white), white);

            vm.ApplyTint(Color.FromRgb(0xF7, 0xF5, 0xF2)); // a near-white cover's tint
            var tint = ((ISolidColorBrush)vm.BackgroundBrush!).Color;
            Assert.True(vm.IsLightTint);
            var onTint = Contrast(Over(BrushColor(vm.PageHoverBrush), tint), tint);
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13_measure.txt"),
                $"album hover: plain Light {plain:F2} (old {Contrast(Over(oldWash, white), white):F2}), light tint {tint} {onTint:F2} (old {Contrast(Over(oldWash, tint), tint):F2})\n");
            Assert.True(plain >= 1.1, $"plain {plain:F2}");
            Assert.True(onTint >= 1.1, $"tint {onTint:F2}");

            vm.ApplyTint(Color.FromRgb(0x13, 0x2A, 0x5E)); // a dark cover keeps the white wash
            Assert.Equal(oldWash, BrushColor(vm.PageHoverBrush));
        }
        finally
        {
            app.RequestedThemeVariant = was;
        }
    }

    [Theory]
    [InlineData("Selector=\"Button.no-hover-scale:pointerover /template/ ContentPresenter\"", "PageHoverBrush")]
    [InlineData("Selector=\"Button.no-hover-scale:pressed /template/ ContentPresenter\"", "PagePressedBrush")]
    [InlineData("Selector=\"Border.quality-pill:pointerover\"", "PageHoverBrush")]
    public void AlbumHeader_HoverWashes_BindThePagePolarity(string anchor, string property) =>
        Assert.EndsWith($"DataContext).{property}}}",
            ViewThemeVisibilityTests.ReadValue("src/Noctis/Views/AlbumDetailView.axaml", anchor, "Background"));

    // ── 6. "Playing Next" pill over the selection bar ──────────────────────────────────────

    internal static Avalonia.Rect InWindow(Avalonia.Visual v, Avalonia.Visual window)
    {
        var m = v.TransformToVisual(window) ?? throw new Xunit.Sdk.XunitException($"{v} not in the window");
        return new Avalonia.Rect(v.Bounds.Size).TransformToAABB(m);
    }

    private static void Navigate(Noctis.ViewModels.MainWindowViewModel vm, string key) =>
        typeof(Noctis.ViewModels.MainWindowViewModel).GetMethod("Navigate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(vm, [key]);

    /// <summary>Songs page, three rows selected (the bar is up), then "Playing Next": the pill
    /// sits above the bar, not on it. Before the fix both were bottom-centred, the pill at 80 px,
    /// the bar at 84 px: the pill covered the bar's lower part.</summary>
    [AvaloniaFact]
    public void PlayingNextPill_RidesAboveTheSelectionBar()
    {
        var persistence = new LyricsPanelDockTests.MemorySettingsPersistence();
        using var b = LyricsPanelDockTests.Start(persistence, 1366, 768);
        Navigate(b.Vm, "songs");
        ArtistAboutSheetTests.PumpUntil(() => b.Vm.CurrentView is Noctis.ViewModels.LibrarySongsViewModel);
        var songs = (Noctis.ViewModels.LibrarySongsViewModel)b.Vm.CurrentView;
        songs.Selection.Count = 3;
        ArtistAboutSheetTests.Pump(6);
        Assert.True(b.Vm.IsSelectionBarUp);
        b.Vm.QueueToast.Show("Playing Next", "Song 1");
        ArtistAboutSheetTests.Pump(6);

        var bar = b.Window.GetVisualDescendants().OfType<Noctis.Views.TrackSelectionBar>().First(x => x.IsEffectivelyVisible);
        var host = b.Window.FindControl<Control>("QueueToastHost")!;
        var barRect = InWindow(bar, b.Window);
        var toastRect = InWindow(host, b.Window);
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13_measure.txt"),
            $"toast lane: bar {barRect} toast {toastRect} (untransformed toast bottom {b.Window.Bounds.Height - host.Margin.Bottom})\n");
        Assert.True(barRect.Height > 0 && toastRect.Height > 0);
        Assert.True(toastRect.Bottom <= barRect.Top - Noctis.Views.MainWindow.ToastAboveBarGap + 0.5,
            $"pill {toastRect} overlaps bar {barRect}");

        // Bar down: the pill goes back to its own place.
        songs.Selection.Count = 0;
        ArtistAboutSheetTests.Pump(6);
        Assert.False(b.Vm.IsSelectionBarUp);
        Assert.Null(host.RenderTransform);
    }

    // ── 7. Full-screen window buttons over the page's corner buttons ───────────────────────

    /// <summary>Albums page in full screen, the window's buttons down (as when full screen
    /// starts): no page corner button lies under them, and they go back when the buttons go.</summary>
    [AvaloniaFact]
    public void FullScreenCaption_LeavesThePageCornerButtonsUncovered()
    {
        if (OperatingSystem.IsMacOS()) return; // macOS keeps its title bar in full screen
        var persistence = new LyricsPanelDockTests.MemorySettingsPersistence();
        using var b = LyricsPanelDockTests.Start(persistence, 1366, 768);
        Navigate(b.Vm, "albums");
        ArtistAboutSheetTests.Pump(6);
        var corner = b.Window.FindControl<StackPanel>("CornerActions")!;
        var caption = b.Window.FindControl<Avalonia.Controls.Border>("FullScreenCaption")!;
        var cornerMargin = corner.Margin;
        b.Window.WindowState = WindowState.FullScreen;
        ArtistAboutSheetTests.Pump(6);
        Assert.Equal(WindowState.FullScreen, b.Window.WindowState);
        Assert.True(caption.IsVisible, "the buttons show when full screen starts");

        var captionRect = InWindow(caption, b.Window);
        var buttons = corner.GetVisualDescendants().OfType<Button>().Where(x => x.IsEffectivelyVisible && x.Bounds.Width > 0).ToList();
        Assert.NotEmpty(buttons);
        var covered = buttons.Select(x => (x, r: InWindow(x, b.Window))).Where(t => t.r.Intersects(captionRect)).ToList();
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13_measure.txt"),
            $"full screen: caption {captionRect}, corner margin {cornerMargin} -> {corner.Margin}, last button {InWindow(buttons[^1], b.Window)}, covered {covered.Count}\n");
        Assert.Empty(covered);

        b.Window.WindowState = WindowState.Normal;
        ArtistAboutSheetTests.Pump(6);
        Assert.Equal(cornerMargin, corner.Margin);
    }

    // ── 8. Sorted sidebar: no playlist drag ────────────────────────────────────────────────

    private sealed class ThreePlaylists : TestPersistenceService
    {
        public int Saves;
        public List<Noctis.Models.Playlist> Initial { get; } = new()
        {
            new Noctis.Models.Playlist { Id = Guid.NewGuid(), Name = "C" },
            new Noctis.Models.Playlist { Id = Guid.NewGuid(), Name = "A" },
            new Noctis.Models.Playlist { Id = Guid.NewGuid(), Name = "B" },
        };
        public override Task<List<Noctis.Models.Playlist>> LoadPlaylistsAsync() => Task.FromResult(Initial.ToList());
        public override Task SavePlaylistsAsync(List<Noctis.Models.Playlist> playlists)
        {
            Saves++;
            return Task.CompletedTask;
        }
    }

    private static void PumpFrames(int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(16);
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Sidebar sorted by name: a playlist row dragged down does not lift (no card, no
    /// gap) and nothing is moved or saved; before, the drop moved it in the saved order and the
    /// sort put it straight back. The folder drag and the playlist page's song drag already
    /// worked this way while sorted.</summary>
    [AvaloniaFact]
    public async Task SortedSidebar_PlaylistRow_DoesNotDrag()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var persistence = new ThreePlaylists();
        var vm = new Noctis.ViewModels.SidebarViewModel(persistence, new FakeLibraryService()) { IsExpanded = true };
        await vm.LoadPlaylistsAsync();
        vm.PlaylistsSortMode = "name";
        var view = new Noctis.Views.SidebarView { DataContext = vm };
        var win = new Window { Width = 260, Height = 900, Content = view };
        win.Show();
        try
        {
            PumpFrames(4);
            var list = view.FindControl<ListBox>("PlaylistList")!;
            var rows = Enumerable.Range(0, 3).Select(i => (ListBoxItem)list.ContainerFromIndex(i)!).ToArray();
            Assert.Equal(new[] { "A", "B", "C" }, rows.Select(r => ((Noctis.Models.PlaylistNavItem)r.DataContext!).Label));
            Point Centre(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), win)!.Value;
            var start = Centre(rows[0]);
            var end = Centre(rows[2]);
            var saves = persistence.Saves;
            win.MouseDown(start, Avalonia.Input.MouseButton.Left);
            for (var k = 1; k <= 8; k++)
            {
                win.MouseMove(new Point(start.X, start.Y + (end.Y - start.Y) * k / 8), Avalonia.Input.RawInputModifiers.LeftMouseButton);
                PumpFrames(2);
            }
            PumpFrames(10);
            Assert.False(view.FindControl<Avalonia.Controls.Border>("PlaylistDragCard")!.IsVisible, "no drag card while sorted");
            Assert.Equal(1, rows[0].Opacity);
            win.MouseUp(end, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
            PumpFrames(30);
            Assert.Equal(new[] { "C", "A", "B" }, vm.Playlists.Select(p => p.Name)); // the saved order untouched
            Assert.Equal(saves, persistence.Saves);
        }
        finally
        {
            win.Close();
        }
    }

    // ── 10. Keyboard focus ring on round buttons ───────────────────────────────────────────

    /// <summary>The ring Tab focus draws around a control (its FocusAdorner, in the window's
    /// adorner layer), as Borders from the outside in.</summary>
    private static List<Avalonia.Controls.Border> FocusRing(Window win, Control focused)
    {
        var layer = Avalonia.Controls.Primitives.AdornerLayer.GetAdornerLayer(focused)!;
        var adorner = layer.Children.OfType<Control>()
            .FirstOrDefault(c => ReferenceEquals(Avalonia.Controls.Primitives.AdornerLayer.GetAdornedElement(c), focused));
        Assert.NotNull(adorner);
        return adorner!.GetSelfAndVisualDescendants().OfType<Avalonia.Controls.Border>().ToList();
    }

    [AvaloniaTheory]
    [InlineData(34, 17)]   // corner-icon / pill-round
    [InlineData(38, 19)]   // album-more-chip
    [InlineData(120, 999)] // a pill
    [InlineData(80, 4)]    // a square-ish button keeps its own corners
    public void FocusRing_FollowsTheButtonsCorners(double size, double radius)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var button = new Button { Width = size, Height = 34, CornerRadius = new CornerRadius(radius), Content = "x" };
        var other = new Button { Content = "y" };
        var win = new Window { Width = 400, Height = 300, Content = new StackPanel { Margin = new Thickness(40), Spacing = 20, Children = { other, button } } };
        win.Show();
        try
        {
            ArtistAboutSheetTests.Pump();
            button.Focus(Avalonia.Input.NavigationMethod.Tab);
            ArtistAboutSheetTests.Pump();
            Assert.True(button.IsFocused);
            var ring = FocusRing(win, button);
            Assert.NotEmpty(ring);
            var outer = ring[0];
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13_measure.txt"),
                $"focus ring {size}x34 r{radius}: " + string.Join("; ", ring.Select(r => $"margin {r.Margin} thickness {r.BorderThickness} radius {r.CornerRadius} bounds {r.Bounds} brush {r.BorderBrush}")) + "\n");
            // Each ring sits outside the button by its margin: its radius grows by as much, so
            // its corners stay concentric with the button's (a pill stays a pill).
            var effective = Math.Min(radius, Math.Min(size, 34) / 2);
            var expected = effective - outer.Margin.Top;
            Assert.True(outer.CornerRadius.TopLeft >= expected - 0.5 || outer.CornerRadius.TopLeft >= outer.Bounds.Height / 2 - 0.5,
                $"outer ring radius {outer.CornerRadius} for a button of radius {radius}");

            // Fluent's own ring (on a control the new style does not touch) has the same two
            // borders in the same colours: only the corners changed.
            var ours = ring.Select(r => (r.BorderThickness, r.Margin, ((ISolidColorBrush)r.BorderBrush!).Color)).ToList();
            var slider = new Slider { Width = 100 };
            ((StackPanel)win.Content!).Children.Add(slider);
            ArtistAboutSheetTests.Pump();
            slider.Focus(Avalonia.Input.NavigationMethod.Tab);
            ArtistAboutSheetTests.Pump();
            var fluent = FocusRing(win, slider);
            Assert.Equal(ours, fluent.Select(r => (r.BorderThickness, r.Margin, ((ISolidColorBrush)r.BorderBrush!).Color)).ToList());
            Assert.Equal(new CornerRadius(0), fluent[0].CornerRadius); // Fluent's: square
        }
        finally
        {
            win.Close();
        }
    }

    // ── 11. A translucent marquee drawn fainter while it scrolls ──────────────────────────

    /// <summary>Brightest pixel (max channel) inside <paramref name="area"/> of a frame.</summary>
    private static int Brightest(Window win, Rect area)
    {
        using var frame = win.CaptureRenderedFrame()!;
        using var ms = new MemoryStream();
        frame.Save(ms);
        ms.Position = 0;
        using var shot = Avalonia.Media.Imaging.WriteableBitmap.Decode(ms);
        var scale = shot.PixelSize.Width / win.Bounds.Width;
        using var l = shot.Lock();
        var px = new byte[4];
        var max = 0;
        for (var y = area.Top; y < area.Bottom; y += 0.5)
        for (var x = area.Left; x < area.Right; x += 0.5)
        {
            System.Runtime.InteropServices.Marshal.Copy(l.Address + (int)(y * scale) * l.RowBytes + (int)(x * scale) * 4, px, 0, 4);
            max = Math.Max(max, Math.Max(px[0], Math.Max(px[1], px[2])));
        }
        return max;
    }

    /// <summary>White text at Opacity 0.5 on black, real Skia (NOCTIS_TEST_SKIA=1): a title that
    /// scrolls (edge fade on) is as bright at its unfaded start as one that fits. Before, the
    /// scrolling one peaked near a quarter (the Opacity applied again with the mask).</summary>
    [AvaloniaFact]
    public void Marquee_TranslucentTitle_SameBrightnessWhileScrolling()
    {
        if (!HeadlessTestApp.RealRendering) return; // needs real Skia drawing
        var still = new Noctis.Controls.MarqueeTextBlock { Text = "WWW", FontSize = 40, Foreground = Brushes.White, Opacity = 0.5, MaxDisplayWidth = 300 };
        var moving = new Noctis.Controls.MarqueeTextBlock
        {
            Text = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWW", FontSize = 40, Foreground = Brushes.White, Opacity = 0.5, MaxDisplayWidth = 300,
        };
        var panel = new StackPanel { Spacing = 30, Margin = new Thickness(20), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        panel.Children.Add(still);
        panel.Children.Add(moving);
        var win = new Window { Width = 500, Height = 300, Background = Brushes.Black, Content = panel };
        win.Show();
        try
        {
            ArtistAboutSheetTests.PumpFor(300);
            if (Environment.GetEnvironmentVariable("NOCTIS_1213_SHOTS") is { Length: > 0 } dir)
                win.CaptureRenderedFrame()!.Save(Path.Combine(dir, "marquee.png"));
            var a = still.TranslatePoint(default, win)!.Value;
            var b = moving.TranslatePoint(default, win)!.Value;
            var stillMax = Brightest(win, new Rect(a.X, a.Y, still.Bounds.Width, still.Bounds.Height));
            var movingMax = Brightest(win, new Rect(b.X, b.Y, 120, moving.Bounds.Height));
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13_measure.txt"),
                $"marquee opacity 0.5: fitting text peak {stillMax} at {a} {still.Bounds}, scrolling text peak {movingMax} at {b} {moving.Bounds}\n");
            Assert.InRange(stillMax, 110, 145);
            Assert.True(Math.Abs(movingMax - stillMax) <= 6, $"scrolling {movingMax} vs fitting {stillMax}");
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>Headless (no Skia): while the fade is on the caller's Opacity is carried by the
    /// text under the mask and the control is held at 1; it comes back once the text fits, and
    /// a new Opacity set while scrolling reaches the text.</summary>
    [AvaloniaFact]
    public void Marquee_OpacityMovesUnderTheFadeWhileScrolling()
    {
        var m = new Noctis.Controls.MarqueeTextBlock { Text = new string('W', 40), FontSize = 30, Opacity = 0.85, MaxDisplayWidth = 200 };
        var win = new Window { Width = 400, Height = 200, Content = m };
        win.Show();
        try
        {
            ArtistAboutSheetTests.Pump(6);
            var viewport = (Avalonia.Controls.Border)m.Content!;
            Assert.NotNull(viewport.OpacityMask);
            Assert.Equal(1, m.Opacity);
            Assert.Equal(0.85, ((Control)viewport.Child!).Opacity, 3);

            m.Opacity = 0.6;
            ArtistAboutSheetTests.Pump();
            Assert.Equal(1, m.Opacity);
            Assert.Equal(0.6, ((Control)viewport.Child!).Opacity, 3);

            m.Text = "W";
            ArtistAboutSheetTests.Pump(6);
            Assert.Null(viewport.OpacityMask);
            Assert.Equal(0.6, m.Opacity, 3);
            Assert.Equal(0.6, m.GetValue(Visual.OpacityProperty), 3);
            Assert.Equal(1, ((Control)viewport.Child!).Opacity);
        }
        finally
        {
            win.Close();
        }
    }

    // ── 12. Suggested songs come with the page ─────────────────────────────────────────────

    /// <summary>The moment the playlist's songs land, the three Suggested rows (and the rail
    /// column they open) are already there: before, a second background scan started only then,
    /// and the rows popped in after it.</summary>
    [AvaloniaFact]
    public async Task PlaylistPage_SuggestedRows_LandWithTheSongs()
    {
        var lib = new FakeLibraryService();
        Noctis.Models.Track T(string title, string artist) => new()
        {
            Id = Guid.NewGuid(), Title = title, Artist = artist, Album = "X", FilePath = TestPaths.Primary("sugg", title + ".mp3"),
        };
        var a = T("One", "Artist A");
        var b = T("Two", "Artist B");
        lib.TrackList.AddRange(new[] { a, b, T("Three", "Artist A"), T("Four", "Artist B"), T("Five", "Artist A"), T("Six", "Other") });
        var persistence = new TestPersistenceService();
        var player = new Noctis.ViewModels.PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new Noctis.ViewModels.SidebarViewModel(persistence, lib);
        var playlist = new Noctis.Models.Playlist { Id = Guid.NewGuid(), Name = "Mix", TrackIds = new() { a.Id, b.Id } };
        sidebar.Playlists.Add(playlist);

        var vm = new Noctis.ViewModels.PlaylistViewModel(playlist, player, lib, persistence, sidebar, null, true);
        int? suggestedWhenSongsLanded = null;
        bool? railWhenSongsLanded = null;
        vm.Tracks.CollectionChanged += (_, _) =>
        {
            if (suggestedWhenSongsLanded != null || vm.Tracks.Count == 0) return;
            suggestedWhenSongsLanded = vm.SuggestedTracks.Count;
            railWhenSongsLanded = vm.ShowSideRailColumn;
        };
        for (var i = 0; i < 200 && suggestedWhenSongsLanded == null; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.Equal(3, suggestedWhenSongsLanded);
        Assert.True(railWhenSongsLanded);
        Assert.True(vm.HasSuggestions);
        Assert.DoesNotContain(vm.SuggestedTracks, t => t.Id == a.Id || t.Id == b.Id || t.Artist == "Other");

        // Refresh still re-picks on its own scan.
        vm.RefreshSuggestionsCommand.Execute(null);
        for (var i = 0; i < 50; i++) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); await Task.Delay(5); }
        Assert.Equal(3, vm.SuggestedTracks.Count);
    }

    // ── 13. Output device name with the volume pop-up open ─────────────────────────────────

    /// <summary>With the volume pop-up open (the Volume button's own tip is switched off then,
    /// GitHub #96), the pop-up's capsule carries the output device's name as its tip, above it;
    /// no tip while the name is unknown.</summary>
    [AvaloniaFact]
    public void VolumePopup_NamesTheOutputDevice()
    {
        var persistence = new LyricsPanelDockTests.MemorySettingsPersistence();
        using var b = LyricsPanelDockTests.Start(persistence, 1366, 768);
        var tracks = ((Noctis.Services.ILibraryService)b.Provider.GetService(typeof(Noctis.Services.ILibraryService))!).Tracks.ToList();
        b.Vm.Player.ReplaceQueueAndPlay(tracks, 0);
        ArtistAboutSheetTests.Pump(6);
        var bar = b.Window.GetVisualDescendants().OfType<Noctis.Views.PlaybackBarView>().First();
        var capsule = bar.FindControl<Avalonia.Controls.Border>("VolumeCapsule")!;
        var button = bar.FindControl<Button>("VolumeButton")!;

        b.Vm.Player.OutputDeviceName = "";
        ArtistAboutSheetTests.Pump();
        Assert.False(ToolTip.GetServiceEnabled(capsule));

        b.Vm.Player.OutputDeviceName = "Speakers (USB DAC)";
        typeof(Noctis.Views.PlaybackBarView).GetMethod("OpenVolumeFlyout",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(bar, null);
        ArtistAboutSheetTests.Pump(6);
        Assert.True(bar.FindControl<Avalonia.Controls.Primitives.Popup>("VolumeFlyout")!.IsOpen);
        Assert.False(ToolTip.GetServiceEnabled(button)); // #96: the button's tip is off while open
        Assert.True(ToolTip.GetServiceEnabled(capsule));
        Assert.Equal("Speakers (USB DAC)", ToolTip.GetTip(capsule));
        Assert.Equal(PlacementMode.Top, ToolTip.GetPlacement(capsule));
    }

    // ── 16. Albums carousel toggle vs Cover Flow ───────────────────────────────────────────

    /// <summary>The carousel glyph before 12-13 (a cover between two turned covers).</summary>
    private const string OldAlbumCarouselIcon = "F1 M9.75 5h4.5A1.75 1.75 0 0 1 16 6.75v10.5A1.75 1.75 0 0 1 14.25 19h-4.5A1.75 1.75 0 0 1 8 17.25V6.75A1.75 1.75 0 0 1 9.75 5Zm0 1.5a.25.25 0 0 0-.25.25v10.5c0 .14.11.25.25.25h4.5a.25.25 0 0 0 .25-.25V6.75a.25.25 0 0 0-.25-.25h-4.5ZM2.6 7.1 6.5 5.9v12.2L2.6 16.9a.75.75 0 0 1-.6-.73V7.83a.75.75 0 0 1 .6-.73ZM21.4 7.1 17.5 5.9v12.2l3.9-1.2a.75.75 0 0 0 .6-.73V7.83a.75.75 0 0 0-.6-.73Z";

    /// <summary>The pixels a glyph lights at 4x on black, real Skia.</summary>
    private static bool[] Lit(Window win, Avalonia.Controls.Shapes.Path path, Geometry data)
    {
        path.Data = data;
        ArtistAboutSheetTests.Pump(4);
        using var frame = win.CaptureRenderedFrame()!;
        using var ms = new MemoryStream();
        frame.Save(ms);
        ms.Position = 0;
        using var shot = Avalonia.Media.Imaging.WriteableBitmap.Decode(ms);
        using var l = shot.Lock();
        var lit = new bool[96 * 96];
        var px = new byte[4];
        for (var y = 0; y < 96; y++)
        for (var x = 0; x < 96; x++)
        {
            System.Runtime.InteropServices.Marshal.Copy(l.Address + y * l.RowBytes + x * 4, px, 0, 4);
            lit[y * 96 + x] = px[1] > 128;
        }
        return lit;
    }

    /// <summary>Height over width of the glyph's largest connected piece (its main shape).</summary>
    private static double MainShapeAspect(bool[] lit)
    {
        var seen = new bool[lit.Length];
        var best = (Count: 0, W: 0, H: 0);
        for (var i = 0; i < lit.Length; i++)
        {
            if (!lit[i] || seen[i]) continue;
            var stack = new Stack<int>();
            stack.Push(i);
            seen[i] = true;
            int n = 0, x0 = 96, x1 = 0, y0 = 96, y1 = 0;
            while (stack.Count > 0)
            {
                var k = stack.Pop();
                n++;
                int x = k % 96, y = k / 96;
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                foreach (var j in new[] { k - 1, k + 1, k - 96, k + 96 })
                    if (j >= 0 && j < lit.Length && Math.Abs(j % 96 - x) <= 1 && lit[j] && !seen[j]) { seen[j] = true; stack.Push(j); }
            }
            if (n > best.Count) best = (n, x1 - x0 + 1, y1 - y0 + 1);
        }
        return (double)best.H / best.W;
    }

    /// <summary>Real Skia (NOCTIS_TEST_SKIA=1): the Albums carousel toggle and the Cover Flow
    /// button sit side by side in the corner. Both used to be a tall cover with something either
    /// side (main shape taller than wide); the carousel is now a wide slide over page dots.</summary>
    [AvaloniaFact]
    public void CarouselToggle_LooksUnlikeCoverFlow()
    {
        if (!HeadlessTestApp.RealRendering) return; // needs real Skia drawing
        AddToPlaylistDialogTests.EnsureAppStyles();
        var app = Avalonia.Application.Current!;
        Geometry G(string key) { Assert.True(app.TryGetResource(key, null, out var g)); return (Geometry)g!; }
        var path = new Avalonia.Controls.Shapes.Path { Fill = Brushes.White, RenderTransform = new ScaleTransform(4, 4), RenderTransformOrigin = RelativePoint.TopLeft };
        var win = new Window { Width = 96, Height = 96, Background = Brushes.Black, Content = new Canvas { Children = { path } } };
        win.Show();
        try
        {
            var coverFlow = Lit(win, path, G("CoverFlowIcon"));
            var carousel = Lit(win, path, G("AlbumCarouselIcon"));
            var old = Lit(win, path, Geometry.Parse(OldAlbumCarouselIcon));
            var (cf, oldA, newA) = (MainShapeAspect(coverFlow), MainShapeAspect(old), MainShapeAspect(carousel));
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13_measure.txt"),
                $"main shape height/width: Cover Flow {cf:F2}, old carousel {oldA:F2}, new carousel {newA:F2}\n");
            if (Environment.GetEnvironmentVariable("NOCTIS_1213_SHOTS") is { Length: > 0 } dir)
            {
                path.Data = G("AlbumCarouselIcon");
                ArtistAboutSheetTests.Pump(4);
                win.CaptureRenderedFrame()!.Save(Path.Combine(dir, "carousel-new.png"));
            }
            Assert.True(carousel.Count(x => x) > 200, "the glyph draws");
            // Cover Flow and the old carousel: a tall cover (portrait). The new one: a wide slide.
            Assert.True(cf > 1.2 && oldA > 1.2, $"cover flow {cf:F2}, old {oldA:F2}");
            Assert.True(newA < 0.8, $"new carousel {newA:F2}");
        }
        finally
        {
            win.Close();
        }
    }
}
