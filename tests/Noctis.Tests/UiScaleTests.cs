using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #145: Settings ▸ Appearance ▸ Interface Size. A layout transform spliced into every
/// window's template (UiScale/UiScaleHost), popups through Popup.InheritsTransform, a fit cap
/// that keeps a window's designed size on screen. Sizes are measured in window coordinates
/// (what the user sees), not in the transformed control's own units.
/// </summary>
public class UiScaleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    private readonly List<Window> _windows = new();

    public UiScaleTests() => UiScale.Install();

    public void Dispose()
    {
        foreach (var w in _windows) { try { w.Close(); } catch { } }
        UiScale.SetFactor(1.0); // process-wide
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private T Track<T>(T w) where T : Window { _windows.Add(w); return w; }

    private static void Pump(int ms = 60)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(2);
        } while (sw.ElapsedMilliseconds < ms);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>A control's box as the window draws it.</summary>
    private static Rect OnScreen(Visual v, Visual root)
        => new Rect(v.Bounds.Size).TransformToAABB(v.TransformToVisual(root)!.Value);

    /// <summary>Equal within a device pixel (layout rounding at a fractional scale).</summary>
    private static void AssertCovers(Rect expected, Rect actual)
    {
        Assert.Equal(expected.X, actual.X, tolerance: 1.0);
        Assert.Equal(expected.Y, actual.Y, tolerance: 1.0);
        Assert.Equal(expected.Width, actual.Width, tolerance: 1.0);
        Assert.Equal(expected.Height, actual.Height, tolerance: 1.0);
    }

    private static UiScaleHost Host(Window w) => w.GetVisualDescendants().OfType<UiScaleHost>().Single();

    [Fact]
    public void Choices_AndSnapping()
    {
        Assert.Equal(100, new AppSettings().UiScalePercent);
        Assert.Equal(new[] { 60, 70, 75, 80, 90, 100, 110, 125, 150, 175, 200 }, AppSettings.UiScaleChoices);
        Assert.Equal(150, AppSettings.SnapUiScale(140));
        Assert.Equal(200, AppSettings.SnapUiScale(900));
        Assert.Equal(60, AppSettings.SnapUiScale(-5));
        Assert.Equal(75, AppSettings.SnapUiScale(76));
        Assert.Equal(60, AppSettings.SnapUiScale(50));
        // Every choice is inside UiScale's sanity bounds, so none is clamped to another size.
        Assert.All(AppSettings.UiScaleChoices, c => Assert.InRange(c / 100.0, UiScale.MinFactor, UiScale.MaxFactor));
        var s = new AppSettings { UiScalePercent = 133 };
        s.ClampToValidRanges();
        Assert.Equal(125, s.UiScalePercent);
    }

    [Fact]
    public void Effective_CapsAtTheFitButNeverBelowOneHundredPercent()
    {
        var room = new Size(1280, 800);
        Assert.Equal(2.0, UiScale.Effective(2.0, room, default));
        Assert.Equal(1.6, UiScale.Effective(2.0, room, new Size(780, 500)));      // 800/500
        Assert.Equal(1.0, UiScale.Effective(2.0, room, new Size(2000, 2000)));    // floor 100%
        Assert.Equal(0.9, UiScale.Effective(0.9, room, new Size(2000, 2000)));    // a shrink stays
        Assert.Equal(0.6, UiScale.Effective(0.6, room, new Size(2000, 2000)));
        Assert.Equal(0.6, UiScale.Effective(0.6, room, new Size(780, 500)));
        Assert.Equal(1.25, UiScale.Effective(1.25, room, new Size(double.NaN, 500)));
    }

    /// <summary>
    /// 200% pushed the window off its screen: the minimum doubled (1560 x 1000) and the window grew
    /// right and down from where it stood, its close button out of reach. The fit keeps the whole
    /// frame in the working area: moved back first, made smaller only when it cannot fit.
    /// </summary>
    [Fact]
    public void FitInWorkingArea_MovesThenShrinksTheFrameIntoTheWorkingArea()
    {
        var area = new PixelRect(0, 0, 1920, 1040);
        // Fits already: untouched.
        Assert.Equal((new PixelPoint(100, 50), new Size(1280, 800)),
            UiScale.FitInWorkingArea(new PixelPoint(100, 50), new Size(1280, 800), default, 1.0, area));
        // Grown to 1560 x 1000 at (600, 300): moved left and up, size kept.
        Assert.Equal((new PixelPoint(360, 40), new Size(1560, 1000)),
            UiScale.FitInWorkingArea(new PixelPoint(600, 300), new Size(1560, 1000), default, 1.0, area));
        // A title bar of 31 and borders of 8 count: the frame fits, not only the client area.
        Assert.Equal((new PixelPoint(0, 0), new Size(1904, 1001)),
            UiScale.FitInWorkingArea(new PixelPoint(-50, 20), new Size(2000, 1100), new Size(16, 39), 1.0, area));
        // 150% screen: DIPs times the scaling, a second monitor's offset kept.
        var right = new PixelRect(1920, 0, 2560, 1400);
        Assert.Equal((new PixelPoint(1920 + 2560 - 1800, 0), new Size(1200, 800)),
            UiScale.FitInWorkingArea(new PixelPoint(4000, -10), new Size(1200, 800), default, 1.5, right));
    }

    /// <summary>The same through the real host: a window at (1000, 600) on the headless screen
    /// goes to 200% and ends inside the working area, and so does one opened there.</summary>
    [AvaloniaFact]
    public void Scale_KeepsTheWindowInsideItsScreen()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var w = Track(new Window { MinWidth = 780, MinHeight = 500, Width = 900, Height = 600 });
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Position = new PixelPoint(1000, 600);
        w.Show();
        Pump();
        var screen = w.Screens.ScreenFromWindow(w);
        Assert.NotNull(screen);
        var area = screen!.WorkingArea;

        UiScale.SetFactor(2.0);
        Pump();
        Assert.Equal(1560, w.MinWidth);
        AssertInside(w, area);

        // Opened at 200%: the start-up check does the same.
        UiScale.SetFactor(1.0);
        Pump();
        UiScale.SetFactor(2.0);
        var opened = Track(new Window { MinWidth = 780, MinHeight = 500, Width = 900, Height = 600 });
        opened.WindowStartupLocation = WindowStartupLocation.Manual;
        opened.Position = new PixelPoint(area.Right - 300, area.Bottom - 200);
        opened.Show();
        Pump();
        AssertInside(opened, area);

        static void AssertInside(Window w, PixelRect area)
        {
            var frame = w.FrameSize ?? w.ClientSize;
            var rect = new PixelRect(w.Position, PixelSize.FromSize(frame, w.RenderScaling));
            Assert.True(area.Contains(rect), $"window {rect} outside the working area {area}");
            Assert.True(w.ClientSize.Width >= w.MinWidth - 0.5, $"client {w.ClientSize} under the minimum {w.MinWidth}");
        }
    }

    /// <summary>100% must be pixel-identical: the real Settings ▸ Appearance page laid out in a
    /// window with the host and in one opted out of it gives the same box for every element.</summary>
    [AvaloniaFact]
    public async Task Default_LayoutIsIdenticalToNoHost()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        vm.SelectedSettingsTab = SettingsViewModel.TabAppearance;

        List<(string, Rect)> Layout(bool exclude)
        {
            var view = new SettingsView { DataContext = vm };
            var w = Track(new Window { Width = 1100, Height = 760, Content = view });
            UiScale.SetExclude(w, exclude);
            w.Show();
            Pump();
            Assert.Equal(!exclude, w.GetVisualDescendants().OfType<UiScaleHost>().Any());
            if (!exclude) Assert.Null(Host(w).LayoutTransform);
            return view.GetVisualDescendants().Where(v => v.IsVisible)
                .Select(v => (v.GetType().Name, OnScreen(v, w))).ToList();
        }

        var plain = Layout(exclude: true);
        var hosted = Layout(exclude: false);
        Assert.True(plain.Count > 500, $"only {plain.Count} visuals");
        Assert.Equal(plain, hosted);
    }

    /// <summary>Applied live: the same controls are drawn 1.5× / 2× as large, and back.</summary>
    [AvaloniaFact]
    public void Scale_AppliesLive_AndScalesEverythingProportionally()
    {
        // Left-aligned: a stretched control fills the window at every scale.
        var label = new TextBlock { Text = "Interface Size", FontSize = 15, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        var button = new Button { Content = "Play", Padding = new Thickness(14, 8) };
        var list = new ListBox
        {
            ItemsSource = Enumerable.Range(1, 50).Select(i => $"Song {i}").ToList(),
            Width = 320, Height = 300, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
        };
        var panel = new StackPanel { Spacing = 8, Children = { label, button, list } };
        var w = Track(new Window { Width = 1600, Height = 1200, Content = panel });
        w.Show();
        Pump();
        var before = new[] { label, button, (Control)list }.Select(c => OnScreen(c, w)).ToArray();
        var rowBefore = OnScreen(list.GetVisualDescendants().OfType<ListBoxItem>().First(), w);

        foreach (var f in new[] { 0.6, 0.75, 1.5, 2.0 })
        {
            UiScale.SetFactor(f);
            Pump();
            Assert.Equal(f, UiScale.GetApplied(w));
            var after = new[] { label, button, (Control)list }.Select(c => OnScreen(c, w)).ToArray();
            for (var i = 0; i < before.Length; i++)
            {
                Assert.Equal(before[i].Width * f, after[i].Width, 1);
                Assert.Equal(before[i].Height * f, after[i].Height, 1);
                Assert.Equal(before[i].Y * f, after[i].Y, 1);
            }
            var rowAfter = OnScreen(list.GetVisualDescendants().OfType<ListBoxItem>().First(), w);
            Assert.Equal(rowBefore.Height * f, rowAfter.Height, 1);

            // Hit-testing follows the transform: the middle of the scaled button is the button.
            var mid = OnScreen(button, w).Center;
            Assert.Contains(button, w.GetVisualsAt(mid).SelectMany(v => v.GetSelfAndVisualAncestors()));
        }

        UiScale.SetFactor(1.0);
        Pump();
        Assert.Null(Host(w).LayoutTransform);
        Assert.Equal(before[1], OnScreen(button, w));
    }

    /// <summary>Menus, tooltips and flyouts live in their own popup hosts outside the window's
    /// transform; while scaled they inherit their target's scale, at 100% they do not.</summary>
    [AvaloniaFact]
    public void Popups_FollowTheScale()
    {
        var button = new Button { Content = "More", Width = 100, Height = 30 };
        var menu = new ContextMenu { ItemsSource = new[] { "Play Next", "Add to Playlist" } };
        button.ContextMenu = menu;
        var tip = new TextBlock { Text = "tip" };
        ToolTip.SetTip(button, tip);
        var flyoutText = new TextBlock { Text = "flyout" };
        var flyout = new Flyout { Content = flyoutText };
        var w = Track(new Window { Width = 800, Height = 600, Content = new StackPanel { Children = { button } } });
        w.Show();
        Pump();

        static double PopupScale(Visual inside)
            => inside.GetVisualAncestors().OfType<LayoutTransformControl>()
                   .FirstOrDefault(l => l is not UiScaleHost)?.LayoutTransform?.Value.M11 ?? 1.0;

        foreach (var f in new[] { 1.0, 1.5, 0.6 })
        {
            UiScale.SetFactor(f);
            Pump();
            menu.Open(button);
            Pump();
            Assert.Equal(f != 1.0, ((Avalonia.Controls.Primitives.Popup)menu.Parent!).InheritsTransform);
            Assert.Equal(f, PopupScale(menu), 3);
            menu.Close();

            ToolTip.SetIsOpen(button, true);
            Pump();
            Assert.Equal(f, PopupScale(tip), 3);
            ToolTip.SetIsOpen(button, false);

            flyout.ShowAt(button);
            Pump();
            Assert.Equal(f, PopupScale(flyoutText), 3);
            flyout.Hide();
            Pump();
        }
    }

    /// <summary>The main window never lays out below its designed minimum (780×500): the
    /// minimum grows with the scale, and whatever size the window ends up at, the content has at
    /// least 780×500 to lay out in. Back at 100% the minimum is the designed one again.</summary>
    [AvaloniaFact]
    public void MainWindow_NeverLaysOutBelowItsDesignedMinimum()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var w = Track(new MainWindow { Width = 780, Height = 500 });
        w.Show();
        Pump();
        Assert.Equal(780, w.MinWidth);

        foreach (var (f, width, height) in new[] { (2.0, 780.0, 500.0), (2.0, 1300.0, 900.0), (1.5, 1600.0, 1000.0) })
        {
            UiScale.SetFactor(f);
            w.Width = width;
            w.Height = height;
            Pump();
            Assert.Equal(780 * f, w.MinWidth);                  // headless: no screen to cap it
            Assert.Equal(500 * f, w.MinHeight);
            var content = UiScale.ContentSize(w);
            Assert.True(content.Width >= 780 - 0.5 && content.Height >= 500 - 0.5,
                $"{f}: client {w.ClientSize}, applied {UiScale.GetApplied(w)}, content {content}");
            // The content fills the window exactly at the applied scale.
            Assert.Equal(w.ClientSize.Width, OnScreen((Control)w.Content!, w).Width, 0);
        }

        UiScale.SetFactor(1.0);
        Pump();
        Assert.Equal(780, w.MinWidth);
        Assert.Equal(500, w.MinHeight);
        Assert.Equal(1.0, UiScale.GetApplied(w));
    }

    /// <summary>Below 100% (down to 60%) the window keeps its designed minimum (it is not
    /// shrunk with the scale), the whole client area is used, and the content lays out in the
    /// larger room the scale gives it.</summary>
    [AvaloniaFact]
    public void MainWindow_BelowOneHundredPercent_KeepsItsMinimum_AndFillsTheWindow()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var w = Track(new MainWindow { Width = 780, Height = 500 });
        w.Show();
        Pump();

        foreach (var (f, width, height) in new[] { (0.6, 780.0, 500.0), (0.7, 1366.0, 728.0), (0.75, 1280.0, 800.0), (0.8, 1600.0, 1000.0) })
        {
            UiScale.SetFactor(f);
            w.Width = width;
            w.Height = height;
            Pump();
            Assert.Equal(f, UiScale.GetApplied(w));
            Assert.Equal(780, w.MinWidth);
            Assert.Equal(500, w.MinHeight);
            var content = UiScale.ContentSize(w);
            Assert.Equal(w.ClientSize.Width / f, content.Width, 1);
            Assert.Equal(w.ClientSize.Height / f, content.Height, 1);
            Assert.Equal(w.ClientSize.Width, OnScreen((Control)w.Content!, w).Width, 0);
            Assert.Equal(w.ClientSize.Height, OnScreen((Control)w.Content!, w).Height, 0);
        }

        UiScale.SetFactor(1.0);
        Pump();
        Assert.Equal(1.0, UiScale.GetApplied(w));
        Assert.Null(Host(w).LayoutTransform);
    }

    /// <summary>The Settings sheet (where Interface Size is picked) must stay whole when the
    /// content has only its designed minimum width — at 200% that is a normal 1560 px window.
    /// It was a fixed 1000 px card, cut off on both sides (close button and rail edge) below
    /// 1000 px of room.</summary>
    [AvaloniaTheory]
    [InlineData(1.0, 780.0, 500.0)]
    [InlineData(2.0, 1560.0, 1000.0)]
    [InlineData(1.25, 1280.0, 800.0)]
    [InlineData(1.0, 1280.0, 800.0)]
    [InlineData(0.6, 780.0, 500.0)]
    [InlineData(0.8, 1366.0, 728.0)]
    public void SettingsSheet_FitsTheWindow(double f, double width, double height)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.SetFactor(f);
        var w = Track(new MainWindow { Width = width, Height = height });
        w.Show();
        w.FindControl<Border>("SettingsOverlay")!.IsVisible = true;
        Pump();
        foreach (var name in new[] { "SettingsCard", "SettingsGlass" })
        {
            var box = OnScreen(w.FindControl<Control>(name)!, w);
            Assert.True(box.X >= 0 && box.Right <= w.ClientSize.Width + 0.5 && box.Y >= 0 && box.Bottom <= w.ClientSize.Height + 0.5,
                $"{name} at {f}: {box} in {w.ClientSize}");
            Assert.Equal(box.X, w.ClientSize.Width - box.Right, 0.5); // centred
            // With room for it, the card keeps its designed 1000 px, as before.
            var card = w.FindControl<Control>(name)!;
            if (UiScale.ContentSize(w).Width >= 1048) Assert.Equal(1000, card.Bounds.Width);
        }
    }

    /// <summary>A pop-up's card stays on screen: the window scales only as far as the card
    /// (plus a gutter) fits; the backdrop still covers the owner 1:1.</summary>
    [AvaloniaFact]
    public void PillDialog_ScalesOnlyAsFarAsTheCardFits_AndTheBackdropStaysOneToOne()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var card = new Grid { Width = 852, Height = 740 };
        var host = new PillDialogHost { Content = card };
        var w = Track(new Window { Width = 1280, Height = 800, Content = host });
        UiScale.SetFactor(2.0);
        w.Show();
        Pump();

        // (852+48) × (740+48) in 1280×800: 800/788 → 1.02.
        Assert.Equal(1.02, UiScale.GetApplied(w));
        var box = OnScreen(card, w);
        Assert.True(box.X >= 0 && box.Y >= 0 && box.Right <= 1280 && box.Bottom <= 800, box.ToString());

        // An owner-sized snapshot placed at window (0,0) must cover exactly the window.
        var image = host.GetVisualDescendants().OfType<Image>().Single(i => i.Name == "PART_Backdrop");
        image.Source = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(16, 10), new Vector(96, 96));
        host.PlaceBackdrop(new Rect(0, 0, 1280, 800));
        Pump();
        AssertCovers(new Rect(0, 0, 1280, 800), OnScreen(image, w));

        // A big enough window takes the whole 200%, and the backdrop follows the new scale.
        w.Width = 2000;
        w.Height = 1700;
        Pump();
        Assert.Equal(2.0, UiScale.GetApplied(w));
        Assert.Equal(852 * 2, OnScreen(card, w).Width, tolerance: 1.0); // the open pose may still be settling
        host.PlaceBackdrop(new Rect(0, 0, 2000, 1700));
        Pump();
        AssertCovers(new Rect(0, 0, 2000, 1700), OnScreen(image, w));
    }

    /// <summary>The setting persists, loads, applies the scale, and a hand-edited value snaps.</summary>
    [AvaloniaFact]
    public async Task Setting_PersistsAndApplies()
    {
        var persistence = new PersistenceService(_root);
        await persistence.SaveSettingsAsync(new AppSettings { UiScalePercent = 175 });
        Assert.Equal(175, PersistenceService.ReadIntSettingAtLaunch(_root, nameof(AppSettings.UiScalePercent), 100));
        Assert.Equal(100, PersistenceService.ReadIntSettingAtLaunch(Path.Combine(_root, "missing"), nameof(AppSettings.UiScalePercent), 100));

        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        Assert.Equal(175, vm.UiScalePercent);
        Assert.Equal(1.75, UiScale.Factor);
        Assert.Equal(175, vm.SelectedUiScaleOption!.Percent);
        Assert.Equal(11, vm.UiScaleOptions.Count);

        vm.SelectedUiScaleOption = vm.UiScaleOptions.Single(o => o.Percent == 125);
        Assert.Equal(1.25, UiScale.Factor);
        await vm.SaveAsync();
        Assert.Equal(125, (await persistence.LoadSettingsAsync()).UiScalePercent);

        vm.UiScalePercent = 160;                     // not a choice: snaps
        Assert.Equal(150, vm.UiScalePercent);
        vm.SelectedUiScaleOption = vm.UiScaleOptions.Single(o => o.Percent == 60);
        Assert.Equal(0.6, UiScale.Factor);
        Assert.Equal("60%", vm.SelectedUiScaleOption!.Label);
        vm.UiScalePercent = 150;
        vm.SelectedUiScaleOption = null;             // ComboBox rebuild: ignored
        Assert.Equal(150, vm.UiScalePercent);
    }

    /// <summary>Settings search finds the card, on the Appearance page.</summary>
    [AvaloniaFact]
    public async Task SettingsSearch_FindsInterfaceSize()
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        var view = new SettingsView { DataContext = vm };
        var w = Track(new Window { Width = 920, Height = 720, Content = view });
        w.Show();
        var box = view.FindControl<TextBox>("SettingsSearchBox")!;
        box.Text = "interface size";
        Pump();
        Assert.Equal(SettingsViewModel.TabAppearance, vm.SelectedSettingsTab);
        Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabAppearance).MatchCount >= 1);
        var combo = view.FindControl<ComboBox>("UiScaleCombo")!;
        Assert.Equal("Interface Size", Avalonia.Automation.AutomationProperties.GetName(combo));
        box.Text = "";
    }

    /// <summary>Discord (Mistery, 11-03): the PNG icons at 110% are the 48 px masks shrunk to
    /// 22 px by area, so a stroke keeps its weight wherever it falls: every source column counts
    /// once, none twice or not at all, and the total coverage is kept.</summary>
    [Theory]
    [InlineData(12)]
    [InlineData(15)]
    [InlineData(18)]
    [InlineData(22)]
    [InlineData(25)]
    [InlineData(30)]
    public void MaskIcon_AreaResample_KeepsEveryColumnsCoverage(int px)
    {
        const int n = 48;
        var alpha = new byte[n * n];
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
                alpha[y * n + x] = (byte)(x % 6 < 2 ? 255 : 0); // 2 px strokes every 6 px
        var scaled = MaskIcon.AreaScaledAlpha(alpha, n, px);
        double before = 0, after = 0;
        foreach (var a in alpha) before += a;
        foreach (var a in scaled) after += a;
        Assert.Equal(before, after * n * n / (px * (double)px), before * 0.01);
        // Rows are alike (the pattern is vertical): no row doubled or dropped (±1 rounding).
        for (var y = 1; y < px; y++)
            for (var x = 0; x < px; x++)
                Assert.InRange(scaled[y * px + x], scaled[x] - 1, scaled[x] + 1);
    }

    /// <summary>Discord (Mistery, 11-03): sidebar icons blurry at 90% / 110%. Captures the sidebar
    /// at each size and reports where each 20 px icon box lands on the device-pixel grid.
    /// Explicit only: NOCTIS_TEST_SKIA=1 and NOCTIS_UISCALE_ICON_SHOTS = folder.</summary>
    [AvaloniaFact]
    public void Shots_SidebarIcons()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_UISCALE_ICON_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        AddToPlaylistDialogTests.EnsureAppStyles();
        foreach (var pct in new[] { 90, 100, 110, 125, 150 })
        {
            UiScale.SetFactor(pct / 100.0);
            var vm = new SidebarViewModel(new TestPersistenceService(), new FakeLibraryService()) { TopBar = new TopBarViewModel() };
            var view = new SidebarView { DataContext = vm, Width = 260, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
            var w = Track(new Window { Width = 600, Height = 900, Content = view, Background = Avalonia.Media.Brushes.Black });
            w.Show();
            Pump(400);
            var boxes = view.GetVisualDescendants()
                .Where(v => v.IsEffectivelyVisible && (v is Control c && c.Classes.Contains("nav-bitmap") || v is PathIcon p && p.Classes.Contains("nav-icon")))
                .Select(v => OnScreen(v, w)).ToList();
            static double Frac(double x) => Math.Abs(x - Math.Round(x));
            var off = boxes.Count == 0 ? 0 : boxes.Average(r => Frac(r.X) + Frac(r.Y)) / 2;
            Console.WriteLine($"icons {pct}%: {boxes.Count} boxes, mean off-grid {off:0.000} px, first "
                + string.Join(" | ", boxes.Take(4).Select(r => $"{r.X:0.###},{r.Y:0.###} {r.Width:0.###}x{r.Height:0.###}")));
            w.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"sidebar-{pct}.png"));
            File.WriteAllLines(Path.Combine(dir, $"sidebar-{pct}.txt"),
                boxes.Select(r => FormattableString.Invariant($"{r.X} {r.Y} {r.Width} {r.Height}")));
            w.Close();
        }
        UiScale.SetFactor(1.0);
    }

    /// <summary>Eyeball captures: Settings ▸ Appearance (with its picker open) and the main
    /// window at 100/150/200%. Explicit only: NOCTIS_TEST_SKIA=1 and NOCTIS_UI145_SHOTS = folder.</summary>
    [AvaloniaFact]
    public async Task Shots_SettingsAndMainWindow()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_UI145_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        vm.SelectedSettingsTab = SettingsViewModel.TabAppearance;

        foreach (var pct in new[] { 100, 150, 200 })
        {
            vm.UiScalePercent = pct;
            var view = new SettingsView { DataContext = vm };
            var sw = Track(new Window { Width = 1600, Height = 1000, Content = view, Background = Avalonia.Media.Brushes.Black });
            sw.Show();
            Pump(400);
            var combo = view.FindControl<ComboBox>("UiScaleCombo")!;
            combo.BringIntoView();
            Pump(200);
            sw.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"settings-appearance-{pct}.png"));
            combo.IsDropDownOpen = true;
            Pump(400);
            sw.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"settings-picker-open-{pct}.png"));
            combo.IsDropDownOpen = false;
            sw.Close();

            var main = Track(new MainWindow { Width = 1600, Height = 1000 });
            main.Show();
            Pump(400);
            main.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"main-window-{pct}.png"));
            main.Close();
        }
    }

    /// <summary>12-10, mini player menu tooltips read "Shuffl", "Repeat:": PopupScaleFit turned
    /// layout rounding off for itself, and the setting is inherited, so the whole popup lost it — a
    /// tooltip's text measured 41.74 wide, its window came out 59 (not 60) and the text was given 41,
    /// wrapping the last letters out of sight (logged live). The content must keep rounding (whole
    /// desired sizes), and arranged in a host a fraction short it still gets its whole desired width.</summary>
    [AvaloniaFact]
    public void PopupScaleFit_KeepsLayoutRoundingForItsContent_SoTextIsNeverGivenLessThanItNeeds()
    {
        var text = new TextBlock { Text = "Shuffle", FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var fit = new PopupScaleFit { Child = text };
        Assert.False(fit.UseLayoutRounding);
        Assert.True(text.UseLayoutRounding);

        var host = new Window { Content = fit, SizeToContent = SizeToContent.WidthAndHeight };
        host.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var desired = text.DesiredSize.Width;
            Assert.Equal(Math.Ceiling(desired), desired, 3); // rounded up to whole units
            // The host a fraction short of the content (what the popup window did).
            fit.Measure(Size.Infinity);
            fit.Arrange(new Rect(0, 0, desired - 0.74, text.DesiredSize.Height));
            Assert.True(text.Bounds.Width >= desired - 0.001, $"text got {text.Bounds.Width}, needs {desired}");
            Assert.Equal(1, text.TextLayout.TextLines.Count);
        }
        finally { host.Close(); }
    }
}
