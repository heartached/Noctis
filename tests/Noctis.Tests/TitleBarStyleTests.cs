using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
/// Settings ▸ Appearance ▸ Title Bar (Discord 12-15, DendyAly: "make this top bar merge with the
/// window itself ... mac os type style of buttons"; Halil: "let the choice for mac os or windows or
/// default bar"). The setting, what each platform offers, and the layout rule: nothing a page can
/// click ever sits under the window's buttons, at any Interface Size. What only the real window can
/// show (drag, snap layouts, resize) is listed in the batch report.
/// </summary>
[Collection("MetadataServiceStatics")]
public class TitleBarStyleTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Noctis.Models.Track track) { }
        public void RecordSkip(Noctis.Models.Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private SettingsViewModel CreateSettings() => new(
        new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistoryService());

    // ── The setting ──

    [Theory]
    [InlineData(null, TitleBarStyle.Default)]
    [InlineData("", TitleBarStyle.Default)]
    [InlineData("Default", TitleBarStyle.Default)]
    [InlineData("windows", TitleBarStyle.Windows)]
    [InlineData(" Mac ", TitleBarStyle.Mac)]
    [InlineData("1", TitleBarStyle.Default)]
    [InlineData("Linux", TitleBarStyle.Default)]
    public void Parse_ReadsNames_AndAnythingElseIsTheSystemBar(string? stored, TitleBarStyle expected) =>
        Assert.Equal(expected, TitleBarStyleSettings.Parse(stored));

    [Fact]
    public void DefaultSetting_IsTheSystemBar() =>
        Assert.Equal(TitleBarStyle.Default, TitleBarStyleSettings.Parse(new AppSettings().TitleBarStyle));

    [Theory]
    // Windows: Noctis draws either style. macOS: its own traffic lights only. Linux: Avalonia's X11
    // window ignores the extend hint (no Wayland backend), so only the system bar.
    [InlineData(true, false, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, false, false)]
    public void Platforms_OfferWhatTheyCanDraw(bool windows, bool mac, bool windowsStyle, bool macStyle)
    {
        Assert.True(WindowTitleBar.IsSupported(TitleBarStyle.Default, windows, mac));
        Assert.Equal(windowsStyle, WindowTitleBar.IsSupported(TitleBarStyle.Windows, windows, mac));
        Assert.Equal(macStyle, WindowTitleBar.IsSupported(TitleBarStyle.Mac, windows, mac));
    }

    [Fact]
    public void IsPerComputer() =>
        Assert.Contains(nameof(AppSettings.TitleBarStyle), PersistenceService.ComputerLocalSettings);

    [AvaloniaFact]
    public async Task Style_SurvivesSaveAndReload_AndAResetBringsTheSystemBarBack()
    {
        var vm = CreateSettings();
        await vm.LoadAsync();
        Assert.Equal(TitleBarStyle.Default, vm.TitleBarStyleMode);
        Assert.Equal("Default", vm.SelectedTitleBarStyleOption?.Value);

        vm.SelectedTitleBarStyleOption = vm.TitleBarStyleOptions.First(o => o.Value == "Mac");
        Assert.Equal(TitleBarStyle.Mac, vm.TitleBarStyleMode);
        await vm.SaveAsync();

        var reloaded = CreateSettings();
        await reloaded.LoadAsync();
        Assert.Equal("Mac", reloaded.GetSettings().TitleBarStyle);
        Assert.Equal(TitleBarStyle.Mac, reloaded.TitleBarStyleMode);

        reloaded.ResetSettingsToDefaults(reloaded.CreateResetSettings());
        Assert.Equal(TitleBarStyle.Default, reloaded.TitleBarStyleMode);
        Assert.DoesNotContain(nameof(AppSettings.TitleBarStyle), SettingsViewModel.ResetKeptSettings);
    }

    [AvaloniaFact]
    public async Task Options_AreThisPlatformsStyles_WithTheirWords()
    {
        var vm = CreateSettings();
        await vm.LoadAsync();
        var expected = Enum.GetValues<TitleBarStyle>().Where(WindowTitleBar.IsSupported).Select(s => s.ToString());
        Assert.Equal(expected, vm.TitleBarStyleOptions.Select(o => o.Value));
        Assert.Equal(WindowTitleBar.IsChoiceOffered, vm.IsTitleBarStyleChoiceOffered);
        foreach (var o in vm.TitleBarStyleOptions)
            Assert.Equal(Noctis.Localization.Loc.T("Settings.TitleBar." + o.Value), o.Label);
        // A ComboBox nulls its selection while it rebuilds its items: the choice stays.
        vm.SelectedTitleBarStyleOption = null;
        Assert.Equal(TitleBarStyle.Default, vm.TitleBarStyleMode);
    }

    // ── The layout rule ──

    [Fact]
    public void SystemBarAndFullScreen_MoveNothing()
    {
        foreach (var style in Enum.GetValues<TitleBarStyle>())
            Assert.Equal(WindowTitleBar.Layout.SystemBar, WindowTitleBar.Compute(style, true, fullScreen: true, sidebarHidden: false));
        Assert.Equal(WindowTitleBar.Layout.SystemBar, WindowTitleBar.Compute(TitleBarStyle.Default, true, false, true));
    }

    [Fact]
    public void Windows_TheCornerButtonsEndAGapLeftOfTheWindowButtons()
    {
        var l = WindowTitleBar.Compute(TitleBarStyle.Windows, true, false, false);
        Assert.True(l.Merged);
        Assert.Equal(32, l.Band);
        // CornerActions keep their own 12 px right margin; reserve + margin = buttons + gap.
        Assert.Equal(WindowTitleBar.WindowsGroupWidth + WindowTitleBar.Gap, l.TopBarRightReserve + 12);
        Assert.Equal(0, l.TopBarLeftReserve);
        Assert.Equal(0, l.RailTopShift);
        Assert.True(l.SheetTop >= l.Band + WindowTitleBar.Gap);
        Assert.Equal(l.Band, l.LyricsPageDrawerShift);
    }

    [Fact]
    public void Mac_TheRailStartsBelowTheLights_AndAPageAtTheEdgeStepsRight()
    {
        var l = WindowTitleBar.Compute(TitleBarStyle.Mac, true, false, false);
        Assert.Equal(WindowTitleBar.MacBand, l.Band);
        Assert.Equal(WindowTitleBar.MacBand, 8 + l.RailTopShift);
        Assert.Equal(0, l.TopBarLeftReserve);
        Assert.Equal(0, l.TopBarRightReserve);
        // The lights sit centred over the 60 px rail (left margin 8).
        Assert.Equal(8 + 30, WindowTitleBar.MacGroupLeft + WindowTitleBar.MacGroupWidth / 2);

        var hidden = WindowTitleBar.Compute(TitleBarStyle.Mac, true, false, sidebarHidden: true);
        // The top bar's title (12 px padding) starts a gap right of the lights.
        Assert.Equal(WindowTitleBar.MacGroupRight + WindowTitleBar.Gap, hidden.TopBarLeftReserve + 12);
    }

    [Fact]
    public void CloseIsReenabled_AfterTheFrameChange_AndBeforeAMenuOpens()
    {
        Assert.True(WindowTitleBar.ReenablesCloseOn(0x0047)); // WM_WINDOWPOSCHANGED
        Assert.True(WindowTitleBar.ReenablesCloseOn(0x0116)); // WM_INITMENU
        Assert.False(WindowTitleBar.ReenablesCloseOn(0x0084)); // WM_NCHITTEST
    }

    /// <summary>The role Avalonia's non-client hit test reads for a point in the window
    /// (PresentationSource.HitTestChromeElement: the topmost visual, then its ancestors).</summary>
    private static WindowDecorationsElementRole RoleAt(Window w, Point p)
    {
        var visual = w.GetVisualAt(p, v => v is { IsVisible: true } && v is not IInputElement { IsHitTestVisible: false });
        for (; visual != null; visual = visual.GetVisualParent())
        {
            var role = WindowDecorationProperties.GetElementRole(visual);
            if (role != WindowDecorationsElementRole.None) return role;
        }
        return WindowDecorationsElementRole.None;
    }

    private static Rect InWindow(Visual v, Window w) =>
        new Rect(v.Bounds.Size).TransformToAABB(v.TransformToVisual(w)!.Value);

    /// <summary>Every control a click can reach that overlaps <paramref name="area"/>, except the
    /// window's own buttons.</summary>
    private static List<string> ClickablesUnder(Window w, Rect area, Visual caption) =>
        w.GetVisualDescendants().OfType<Control>()
            .Where(c => c is Button or ToggleButton or TextBox or ComboBox or Slider or ScrollBar or ListBoxItem)
            .Where(c => c.IsEffectivelyVisible && c.IsHitTestVisible && c.Bounds.Width > 0 && c.Bounds.Height > 0)
            .Where(c => !caption.IsVisualAncestorOf(c))
            .Where(c => InWindow(c, w).Intersect(area) is { Width: > 0.5, Height: > 0.5 })
            .Select(c => $"{c.GetType().Name} {c.Name} {InWindow(c, w)}")
            .ToList();

    [AvaloniaTheory]
    [InlineData("Windows", 1.0, 1280, 800)]
    [InlineData("Windows", 0.6, 1280, 800)]
    [InlineData("Windows", 2.0, 1920, 1080)]
    [InlineData("Windows", 1.0, 780, 500)]
    [InlineData("Mac", 1.0, 1280, 800)]
    [InlineData("Mac", 0.6, 1280, 800)]
    [InlineData("Mac", 2.0, 1920, 1080)]
    public void NoPageControl_SitsUnderTheWindowButtons(string style, double scale, int width, int height)
    {
        // The buttons Noctis draws (and the Windows style at all) exist on Windows only: macOS
        // keeps its own traffic lights, Linux has no choice (WindowTitleBar).
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Noctis draws the window's buttons on Windows only");
        UiScale.Install();
        UiScale.SetFactor(scale);
        using var b = ArtistAboutSheetTests.Start(width, height);
        try
        {
            b.Window.DataTemplates.Insert(0, new CachedViewLocator(new Dictionary<Type, Func<Control>>
            {
                [typeof(LibrarySongsViewModel)] = () => new LibrarySongsView(),
                [typeof(AlbumDetailViewModel)] = () => new AlbumDetailView(),
                [typeof(LyricsViewModel)] = () => new LyricsView(),
            }));
            b.Window.Width = width;
            b.Window.Height = height;
            ArtistAboutSheetTests.PumpUntilStartedUp(b.Window);
            b.Vm.Settings.TitleBarStyle = style;
            var caption = b.Window.FindControl<WindowCaptionButtons>("WindowCaption")!;
            foreach (var (page, sidebarHidden, queue) in new[]
                     {
                         ("home", false, false), ("songs", false, false), ("albums", false, false),
                         ("artists", false, false), ("album", false, false), ("artist", false, false),
                         ("lyrics", false, false), ("lyrics", false, true), ("albums", false, true),
                         ("albums", true, false), ("album", true, false),
                     })
            {
                b.Vm.Settings.SidebarAutoHide = sidebarHidden;
                b.Vm.Player.IsQueuePopupOpen = false;
                FullScreenWindowButtonsShotsTests.Open(b, page);
                if (queue) b.Vm.Player.IsQueuePopupOpen = true;
                ArtistAboutSheetTests.PumpFor(400);

                Assert.True(caption.IsVisible, $"{page}: the window's buttons show");
                var group = b.Window.FindControl<StackPanel>(style == "Mac" ? "MacButtons" : "WindowsButtons")
                            ?? caption.GetVisualDescendants().OfType<StackPanel>().First(p => p.Name == (style == "Mac" ? "MacButtons" : "WindowsButtons"));
                Assert.True(group.IsEffectivelyVisible);
                var area = InWindow(group, b.Window);
                // At the window's corner.
                Assert.InRange(area.Top, -1, 1);
                if (style == "Mac") Assert.InRange(area.Left - WindowTitleBar.MacGroupLeft * scale, -1, 1);
                else Assert.InRange(area.Right - b.Window.ClientSize.Width, -1, 1);

                var under = ClickablesUnder(b.Window, area, caption);
                Assert.True(under.Count == 0, $"{style} {scale} {width}x{height} {page} hidden={sidebarHidden} queue={queue}: under the buttons: {string.Join("; ", under)}");

                // Windows hit-tests the maximize button as HTMAXBUTTON (snap layouts) and close as HTCLOSE.
                var buttons = group.Children.OfType<Button>().ToList();
                Assert.Equal(WindowDecorationsElementRole.MaximizeButton, RoleAt(b.Window, InWindow(buttons[style == "Mac" ? 2 : 1], b.Window).Center));
                Assert.Equal(WindowDecorationsElementRole.CloseButton, RoleAt(b.Window, InWindow(buttons[style == "Mac" ? 0 : 2], b.Window).Center));
                Assert.Equal(WindowDecorationsElementRole.MinimizeButton, RoleAt(b.Window, InWindow(buttons[style == "Mac" ? 1 : 0], b.Window).Center));
            }

            // The Settings sheet's top edge stays below the buttons' band.
            b.Vm.Settings.SidebarAutoHide = false;
            FullScreenWindowButtonsShotsTests.Open(b, "settings");
            ArtistAboutSheetTests.PumpFor(800);
            var card = ArtistAboutSheetTests.Named<Border>(b, "SettingsCard");
            var band = (style == "Mac" ? WindowTitleBar.MacBand : WindowTitleBar.WindowsBand) * UiScale.GetApplied(b.Window);
            Assert.True(InWindow(card, b.Window).Top >= band, $"Settings card top {InWindow(card, b.Window).Top} under the band {band}");
        }
        finally
        {
            UiScale.SetFactor(1.0);
        }
    }

    /// <summary>The window in the background: Windows glyphs fade as Windows' own do, the Mac
    /// lights turn grey; the pointer on them brings them back. Restore glyph while maximized.</summary>
    [AvaloniaFact]
    public void Buttons_FollowTheWindowsStateAndActivity()
    {
        var caption = new WindowCaptionButtons { ButtonStyle = TitleBarStyle.Windows };
        var w = new Window { Width = 400, Height = 200, Content = caption };
        w.Show();
        ArtistAboutSheetTests.Pump();
        var glyphs = caption.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
            .Where(p => p.Classes.Contains("glyph") && p.IsEffectivelyVisible).ToList();
        Assert.Equal(3, glyphs.Count);
        Assert.All(glyphs, g => Assert.Equal(1, g.Opacity));
        caption.Classes.Set("inactive", true);
        ArtistAboutSheetTests.Pump(1);
        Assert.All(glyphs, g => Assert.Equal(0.45, g.Opacity));

        caption.ButtonStyle = TitleBarStyle.Mac;
        ArtistAboutSheetTests.Pump(1);
        var lights = caption.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().ToList();
        Assert.Equal(3, lights.Count);
        Assert.All(lights, l => Assert.Equal(0.22, l.Opacity));

        caption.Classes.Set("inactive", false);
        w.WindowState = WindowState.Maximized;
        ArtistAboutSheetTests.Pump();
        Assert.Contains("maximized", caption.Classes);
        Assert.Equal(Noctis.Localization.Loc.T("Main.WindowRestore"),
            Avalonia.Automation.AutomationProperties.GetName(caption.GetVisualDescendants().OfType<Button>().First(b => b.Name == "MacZoomButton")));
        w.Close();
    }

    [AvaloniaFact]
    public void TheWindowDrags_FromTheBarsBackgroundAndTitle_NotFromItsButtons()
    {
        // The buttons Noctis draws (and the Windows style at all) exist on Windows only: macOS
        // keeps its own traffic lights, Linux has no choice (WindowTitleBar).
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Noctis draws the window's buttons on Windows only");
        using var b = ArtistAboutSheetTests.Start(1280, 800);
        b.Window.DataTemplates.Insert(0, new CachedViewLocator(new Dictionary<Type, Func<Control>>
        {
            [typeof(LyricsViewModel)] = () => new LyricsView(),
        }));
        b.Window.Width = 1280;
        b.Window.Height = 800;
        ArtistAboutSheetTests.PumpUntilStartedUp(b.Window);
        FullScreenWindowButtonsShotsTests.Open(b, "albums");
        ArtistAboutSheetTests.PumpFor(300);
        var corner = ArtistAboutSheetTests.Named<StackPanel>(b, "CornerActions");
        var firstCornerButton = corner.GetVisualDescendants().OfType<Button>().First(x => x.IsEffectivelyVisible);
        var title = b.Window.GetVisualDescendants().OfType<TopBarView>().First()
            .GetVisualDescendants().OfType<TextBlock>().First(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text));

        // The system bar: no drag area of Noctis's own (the roles do nothing without the extend
        // hint, and the area takes no input).
        Assert.False(ArtistAboutSheetTests.Named<Border>(b, "TitleBarDragArea").IsVisible);
        Assert.False(b.Window.ExtendClientAreaToDecorationsHint);

        b.Vm.Settings.TitleBarStyle = "Windows";
        ArtistAboutSheetTests.PumpFor(200);
        Assert.True(b.Window.ExtendClientAreaToDecorationsHint);
        Assert.True(WindowTitleBar.GetIsMerged(b.Window));
        var bar = InWindow(ArtistAboutSheetTests.Named<Grid>(b, "TopBarRow"), b.Window);
        // Empty bar between the title and the corner buttons, and above the sidebar rail.
        Assert.Equal(WindowDecorationsElementRole.TitleBar, RoleAt(b.Window, new Point(bar.Center.X, bar.Top + 4)));
        Assert.Equal(WindowDecorationsElementRole.TitleBar, RoleAt(b.Window, new Point(30, 3)));
        Assert.Equal(WindowDecorationsElementRole.TitleBar, RoleAt(b.Window, InWindow(title, b.Window).Center));
        Assert.Equal(WindowDecorationsElementRole.None, RoleAt(b.Window, InWindow(firstCornerButton, b.Window).Center));

        // The lyrics page's backdrop fills the band: its own strip drags there.
        FullScreenWindowButtonsShotsTests.Open(b, "lyrics");
        ArtistAboutSheetTests.PumpFor(400);
        var strip = b.Window.GetVisualDescendants().OfType<Border>().First(x => x.Name == "TitleBarDragStrip");
        Assert.True(strip.IsEffectivelyVisible);
        Assert.Equal(WindowDecorationsElementRole.TitleBar, RoleAt(b.Window, new Point(b.Window.ClientSize.Width / 2 + 200, 10)));

        // Full screen: no buttons, no drag (FullScreenCaption takes over), no room kept.
        b.Window.WindowState = WindowState.FullScreen;
        ArtistAboutSheetTests.PumpFor(300);
        Assert.False(ArtistAboutSheetTests.Named<WindowCaptionButtons>(b, "WindowCaption").IsVisible);
        Assert.False(WindowTitleBar.GetIsMerged(b.Window));
        Assert.False(strip.IsEffectivelyVisible);
        Assert.Equal(0, ArtistAboutSheetTests.Named<Border>(b, "TopBarRightReserve").Width);
        b.Window.WindowState = WindowState.Normal;
        ArtistAboutSheetTests.PumpFor(300);
        Assert.True(ArtistAboutSheetTests.Named<WindowCaptionButtons>(b, "WindowCaption").IsVisible);
    }

    /// <summary>Default stays today's window: switching to a merged style and back leaves every
    /// moved control exactly where it was, live, without a restart.</summary>
    [AvaloniaFact]
    public void BackToDefault_PutsEverythingBack()
    {
        using var b = ArtistAboutSheetTests.Start(1280, 800);
        b.Window.Width = 1280;
        b.Window.Height = 800;
        ArtistAboutSheetTests.PumpUntilStartedUp(b.Window);
        FullScreenWindowButtonsShotsTests.Open(b, "albums");
        ArtistAboutSheetTests.PumpFor(300);
        var names = new[] { "TopBarRow", "CornerActions", "SidebarWrapper", "SidebarResizeGrip", "PageHost", "ContentDockPanel" };
        Dictionary<string, (Rect Bounds, Thickness Margin)> Snapshot() => names.ToDictionary(n => n, n =>
        {
            var c = ArtistAboutSheetTests.Named<Control>(b, n);
            return (InWindow(c, b.Window), c.Margin);
        });
        var before = Snapshot();
        var glassMargin = ArtistAboutSheetTests.Named<Control>(b, "SettingsGlass").Margin;

        foreach (var style in new[] { "Windows", "Mac", "Default" })
        {
            b.Vm.Settings.TitleBarStyle = style;
            ArtistAboutSheetTests.PumpFor(200);
        }
        var after = Snapshot();
        foreach (var n in names)
            Assert.True(before[n] == after[n], $"{n}: {before[n]} -> {after[n]}");
        Assert.Equal(glassMargin, ArtistAboutSheetTests.Named<Control>(b, "SettingsGlass").Margin);
        Assert.False(b.Window.ExtendClientAreaToDecorationsHint);
        Assert.Equal(-1, b.Window.ExtendClientAreaTitleBarHeightHint);
        Assert.False(ArtistAboutSheetTests.Named<WindowCaptionButtons>(b, "WindowCaption").IsVisible);
        Assert.Equal(0, ArtistAboutSheetTests.Named<Grid>(b, "TopBarRow").MinHeight);

        // And the merged styles did move it.
        b.Vm.Settings.TitleBarStyle = "Mac";
        ArtistAboutSheetTests.PumpFor(200);
        Assert.Equal(WindowTitleBar.MacBand, ArtistAboutSheetTests.Named<Control>(b, "SidebarWrapper").Margin.Top);
    }

    /// <summary>macOS 12-21: a double-click in the Mac style's band zoomed the window by the
    /// system and Noctis toggled it straight back, so nothing happened. The second press arrives
    /// with the state the system already gave the window.</summary>
    [Theory]
    [InlineData(WindowState.Normal, WindowState.Maximized, true)]   // the system zoomed it
    [InlineData(WindowState.Maximized, WindowState.Normal, true)]   // the system put it back
    [InlineData(WindowState.Normal, WindowState.Minimized, true)]   // "Minimize" in System Settings
    [InlineData(WindowState.Normal, WindowState.Normal, false)]     // a drag area the system left alone
    [InlineData(WindowState.Maximized, WindowState.Maximized, false)]
    public void ADoubleClickTheSystemAnswered_IsNotToggledAgain(WindowState first, WindowState second, bool answered)
    {
        Assert.Equal(answered, WindowTitleBar.SystemAnsweredDoubleClick(first, second));
    }
}
