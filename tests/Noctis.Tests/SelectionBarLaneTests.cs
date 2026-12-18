using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17, the song lists' selection bar ("3 selected | Add to playlist | Play Next | Add to
/// Favorites | x"): (a) it sat in the middle of its page, beside the sidebar, off the player bar's
/// centre line (45 px with the icon rail, 102 px with the sidebar expanded, 7.5 px auto-hidden,
/// at 1280 px); it now rests on the island's lane on every page: its centre line, 18 px over its
/// top. (b) It wears the island's own surface (Styles.axaml island-surface), not a look of its
/// own, and its text reads on every theme. (c) No X: Esc, a click beside the rows, Done and Enter
/// put it down on every page (TrackListSelection1205Tests, ArtistsToPlaylistTests).
/// </summary>
public class SelectionBarLaneTests
{
    private readonly ITestOutputHelper _o;
    public SelectionBarLaneTests(ITestOutputHelper o) => _o = o;

    private static void Navigate(MainWindowViewModel vm, string key) =>
        typeof(MainWindowViewModel).GetMethod("Navigate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [key]);

    private static void Play(ArtistAboutSheetTests.Boot b)
    {
        b.Vm.Player.ReplaceQueueAndPlay(b.Provider.GetRequiredService<ILibraryService>().Tracks.ToList(), 0);
        ArtistAboutSheetTests.Pump();
    }

    /// <summary>Shows the bar of the page <paramref name="host"/> (two or more selected).</summary>
    private static TrackSelectionBar ShowBar(ArtistAboutSheetTests.Boot b, string host)
    {
        TrackSelectionState state;
        switch (host)
        {
            case "songs":
                Navigate(b.Vm, "songs");
                ArtistAboutSheetTests.PumpUntil(() => b.Vm.CurrentView is LibrarySongsViewModel);
                state = ((LibrarySongsViewModel)b.Vm.CurrentView).Selection;
                break;
            case "album":
                b.Vm.OpenAlbumDetail(b.Provider.GetRequiredService<ILibraryService>().Albums.First());
                ArtistAboutSheetTests.PumpUntil(() => b.Vm.CurrentView is AlbumDetailViewModel);
                state = ((AlbumDetailViewModel)b.Vm.CurrentView).Selection;
                break;
            default:
                Navigate(b.Vm, "artists");
                ArtistAboutSheetTests.PumpUntil(() => b.Vm.CurrentView is LibraryArtistsViewModel);
                state = ((LibraryArtistsViewModel)b.Vm.CurrentView).Selection;
                break;
        }
        state.Count = 3;
        ArtistAboutSheetTests.Pump(30);
        return b.Window.GetVisualDescendants().OfType<TrackSelectionBar>().Single(x => x.IsEffectivelyVisible && ReferenceEquals(x.DataContext, state));
    }

    private void AssertOnTheLane(ArtistAboutSheetTests.Boot b, TrackSelectionBar bar, string what)
    {
        ArtistAboutSheetTests.Pump(30);
        var r = UiBatch1213Tests.InWindow(bar, b.Window);
        var island = b.Window.FindControl<Control>("PlaybackIsland")!;
        var parent = (Visual)island.GetVisualParent()!;
        // The island's centre line: its slot in the window less its margins (a docked panel's room).
        var centre = parent.TranslatePoint(new Point((parent.Bounds.Width + island.Margin.Left - island.Margin.Right) / 2, 0), b.Window)!.Value.X;
        var top = island.IsVisible
            ? UiBatch1213Tests.InWindow(island, b.Window).Top
            : b.Window.Bounds.Height - island.Margin.Bottom - MainWindow.IslandSlotHeight;
        // Nothing it lies in cuts it (a page clips to its bounds): where the page leaves less
        // room than half the bar each side of the line, it stays as near the line as it fits.
        double left = double.MinValue, right = double.MaxValue;
        for (var a = bar.GetVisualParent(); a != null && a is not TopLevel; a = a.GetVisualParent())
            if (a.ClipToBounds)
            {
                var clip = UiBatch1213Tests.InWindow(a, b.Window);
                Assert.True(r.Left >= clip.Left - 0.5 && r.Right <= clip.Right + 0.5, $"{what}: cut by {a.GetType().Name} {clip}");
                left = Math.Max(left, clip.Left);
                right = Math.Min(right, clip.Right);
            }
        var expected = Math.Clamp(centre, left + r.Width / 2, right - r.Width / 2);
        _o.WriteLine($"{what}: window {b.Window.Bounds.Size}, island centre {centre:0.#} top {top:0.#} (shown {island.IsVisible}); bar {r} centre {r.Center.X:0.#}");
        Assert.True(Math.Abs(r.Center.X - expected) < 0.5, $"{what}: bar centre {r.Center.X:0.#}, expected {expected:0.#} (the island's line {centre:0.#})");
        Assert.True(Math.Abs(r.Bottom - (top - MainWindow.SelectionBarGap)) < 0.5, $"{what}: bar bottom {r.Bottom:0.#}, island top {top:0.#}");
    }

    [AvaloniaTheory]
    [InlineData("songs")]
    [InlineData("album")]
    [InlineData("artists")]
    public void Bar_RestsOnTheIslandsLane_WithTheSidebarExpandedCollapsedOrHidden_AndAPanelDocked(string host)
    {
        using var b = LyricsPanelDockTests.Start(new LyricsPanelDockTests.MemorySettingsPersistence(), 1366, 768);
        var bar = ShowBar(b, host);
        AssertOnTheLane(b, bar, "nothing loaded");
        Play(b);
        AssertOnTheLane(b, bar, "island up");
        b.Vm.Settings.SidebarAlwaysExpanded = !b.Vm.Settings.SidebarAlwaysExpanded;
        AssertOnTheLane(b, bar, $"sidebar expanded {b.Vm.Settings.SidebarAlwaysExpanded}");
        b.Vm.Settings.SidebarAlwaysExpanded = !b.Vm.Settings.SidebarAlwaysExpanded;
        AssertOnTheLane(b, bar, $"sidebar expanded {b.Vm.Settings.SidebarAlwaysExpanded}");
        b.Vm.IsSidebarHidden = true;
        AssertOnTheLane(b, bar, "sidebar hidden");
        b.Vm.IsSidebarHidden = false;
        b.Vm.Player.IsQueuePopupOpen = true;
        AssertOnTheLane(b, bar, "queue open");
        b.Vm.Player.IsQueuePopupOpen = false;
        b.Vm.Settings.LyricsPanelDocked = true;
        Assert.True(b.Vm.IsLyricsPanelBesidePage || host != "songs");
        AssertOnTheLane(b, bar, $"lyrics panel docked (beside {b.Vm.IsLyricsPanelBesidePage})");
        b.Window.Width = 1100;
        AssertOnTheLane(b, bar, "narrow window");
        b.Vm.Settings.LyricsPanelDocked = false;
        AssertOnTheLane(b, bar, "narrow window, no panel");
    }

    [AvaloniaFact]
    public void Bar_RestsOnTheLane_RightToLeft()
    {
        using var b = LyricsPanelDockTests.Start(new LyricsPanelDockTests.MemorySettingsPersistence(), 1366, 768);
        b.Window.FlowDirection = FlowDirection.RightToLeft;
        Play(b);
        var bar = ShowBar(b, "songs");
        AssertOnTheLane(b, bar, "right to left");
        b.Vm.Settings.SidebarAlwaysExpanded = !b.Vm.Settings.SidebarAlwaysExpanded;
        AssertOnTheLane(b, bar, "right to left, sidebar toggled");
    }

    /// <summary>The island's surface, the same rules on both (they cannot drift apart): ring,
    /// glass, wash; and no shadow, as the island has none.</summary>
    [AvaloniaFact]
    public void Bar_WearsTheIslandsSurface()
    {
        using var b = LyricsPanelDockTests.Start(new LyricsPanelDockTests.MemorySettingsPersistence(), 1366, 768);
        Play(b);
        var bar = ShowBar(b, "songs");
        var island = b.Window.GetVisualDescendants().OfType<PlaybackBarView>().First(v => v.IsEffectivelyVisible);
        var ring = island.FindControl<Border>("IslandBorder")!;
        var glass = island.FindControl<GlassPanel>("IslandGlass")!;
        var lift = island.FindControl<Border>("IslandLift")!;
        var barRing = bar.FindControl<Border>("Bar")!;
        var barGlass = bar.FindControl<GlassPanel>("BarGlass")!;
        var barLift = barGlass.GetVisualDescendants().OfType<Border>().First(x => x.Classes.Contains("island-lift"));

        Assert.Contains("island-surface", ring.Classes);
        Assert.Contains("island-surface", barRing.Classes);
        Assert.Same(ring.BorderBrush, barRing.BorderBrush);
        Assert.Equal(ring.BorderThickness, barRing.BorderThickness);
        Assert.Equal(ring.CornerRadius, barRing.CornerRadius);
        Assert.Equal(glass.CornerRadius, barGlass.CornerRadius);
        Assert.Equal(glass.BlurRadius, barGlass.BlurRadius);
        Assert.Equal(glass.EdgeThickness, barGlass.EdgeThickness);
        Assert.Same(lift.Background, barLift.Background);
        Assert.Equal(lift.CornerRadius, barLift.CornerRadius);
        Assert.Equal(0, barRing.BoxShadow.Count);
        Assert.Equal(0, ring.BoxShadow.Count);
        // The fill: the island's colour at its Glass Opacity, over the page, made opaque (Liquid Glass off).
        var fill = ((ISolidColorBrush)glass.Background!).Color;
        var opacity = ((ISolidColorBrush)glass.Background!).Opacity;
        b.Window.TryFindResource("AppMainBackgroundColor", b.Window.ActualThemeVariant, out var pageColor);
        var page = b.Vm.IslandBackdropColor ?? (Color)pageColor!;
        Assert.False(barGlass.EffectiveGlassActive);
        Assert.Equal(IslandContrast.Surface(page, fill, opacity), ((ISolidColorBrush)barGlass.Background!).Color);
        Assert.Equal(1, ((ISolidColorBrush)barGlass.Background!).Opacity);
    }

    /// <summary>With Liquid Glass on, the island's tint at its Glass Opacity over the frost; the frost
    /// fades with the bar (GlassPanel.Fade), so a bar that is down leaves no frosted pill behind.</summary>
    [AvaloniaFact]
    public void Bar_WithLiquidGlass_TintsTheFrostAsTheIsland_AndItsFrostGoesWithIt()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var state = new TrackSelectionState { Count = 3 };
        var bar = new TrackSelectionBar { DataContext = state };
        var win = new Window { Width = 900, Height = 300, Content = new Grid { Children = { bar } } };
        win.Show();
        try
        {
            ArtistAboutSheetTests.Pump(20);
            var glass = bar.FindControl<GlassPanel>("BarGlass")!;
            glass.UseAppGlass = false;
            glass.IsGlassActive = true;
            bar.UpdateSurface();
            win.TryFindResource("IslandBackgroundColor", win.ActualThemeVariant, out var fillColor);
            var fill = (Color)fillColor!;
            var tint = (ISolidColorBrush)glass.Background!;
            Assert.Equal(fill, tint.Color);
            Assert.Equal((double)Application.Current!.FindResource("GlassMenuTintOpacity")!, tint.Opacity, 3);
            // The style's value (a transition eases towards it, and never finishes in the headless host).
            Assert.Equal(1, glass.GetBaseValue(GlassPanel.FadeProperty).Value);
            state.Count = 0;
            ArtistAboutSheetTests.Pump(10);
            Assert.False(bar.FindControl<Border>("Bar")!.Classes.Contains("visible"));
            Assert.Equal(0, glass.GetBaseValue(GlassPanel.FadeProperty).Value);
        }
        finally { win.Close(); }
    }

    /// <summary>Its count, labels and icons read on what it shows, Light theme included.</summary>
    [AvaloniaTheory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void Bar_TextReads_OnEveryTheme(string variant)
    {
        var theme = variant == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
        using var b = LyricsPanelDockTests.Start(new LyricsPanelDockTests.MemorySettingsPersistence(), 1366, 768, theme);
        Play(b);
        var bar = ShowBar(b, "songs");
        bar.UpdateSurface();
        ArtistAboutSheetTests.Pump(6);
        var count = bar.FindControl<TextBlock>("CountLabel")!;
        var label = bar.FindControl<Button>("PlayNextButton")!.GetVisualDescendants().OfType<TextBlock>().First();
        var icon = bar.FindControl<Button>("PlayNextButton")!.GetVisualDescendants().OfType<LineIcon>().First();
        foreach (var (name, brush) in new[] { ("count", count.Foreground), ("label", label.Foreground), ("icon", icon.Foreground) })
        {
            var c = ((ISolidColorBrush)brush!).Color;
            var contrast = AlbumTintPalette.Contrast(AlbumTintPalette.Flatten(c, bar.SurfaceColor), bar.SurfaceColor);
            _o.WriteLine($"{variant} {name}: {c} on {bar.SurfaceColor}: {contrast:0.0}:1");
            Assert.True(contrast >= IslandContrast.MinTextContrast, $"{variant} {name}: {c} on {bar.SurfaceColor} at {contrast:0.0}:1");
        }
    }

    /// <summary>No X; the count's text and the last button's label stand as far in from their ends.</summary>
    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Bar_HasNoX_AndItsEndsAreBalanced(bool checkMode, bool canRemove)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var state = new TrackSelectionState { Count = 3, IsCheckMode = checkMode, CanRemove = canRemove };
        var bar = new TrackSelectionBar { DataContext = state };
        var win = new Window { Width = 1100, Height = 300, Content = new Grid { Children = { bar } } };
        win.Show();
        try
        {
            ArtistAboutSheetTests.Pump(20);
            Assert.Null(bar.FindControl<Button>("ClearButton"));
            var pill = bar.FindControl<Border>("Bar")!;
            var p = UiBatch1213Tests.InWindow(pill, win);
            var count = UiBatch1213Tests.InWindow(bar.FindControl<TextBlock>("CountLabel")!, win);
            var row = (StackPanel)bar.FindControl<TextBlock>("CountLabel")!.GetVisualParent()!;
            var last = row.Children.OfType<Button>().Last(x => x.IsVisible);
            // The last button's label (Done: the accent pill's own edge).
            var end = checkMode ? UiBatch1213Tests.InWindow(last, win).Right
                : UiBatch1213Tests.InWindow(last.GetVisualDescendants().OfType<TextBlock>().Last(), win).Right;
            var left = count.Left - p.Left;
            var right = p.Right - end;
            var edge = pill.BorderThickness.Left + 6; // the ring, then the bar's padding
            _o.WriteLine($"check {checkMode} remove {canRemove}: last {last.Name}, left {left:0.#}, right {right:0.#}");
            Assert.Equal(edge + 10, left, 0.5); // the count's 10 margin
            if (checkMode) Assert.Equal(edge, right, 0.5); // the Done pill: as near its end as the padding
            else Assert.Equal(left, right, 0.5); // the last label: its button's 10 padding
        }
        finally { win.Close(); }
    }

    /// <summary>The owner dislikes a zoom on hover (artist page pills, 12-17): none on this bar.</summary>
    [AvaloniaFact]
    public void Bar_ButtonsDoNotZoomOnHover()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var bar = new TrackSelectionBar { DataContext = new TrackSelectionState { Count = 3 } };
        var win = new Window { Width = 1100, Height = 300, Content = new Grid { Children = { bar } } };
        win.Show();
        try
        {
            ArtistAboutSheetTests.Pump(20);
            foreach (var name in new[] { "AddToPlaylistButton", "PlayNextButton", "FavoriteButton" })
            {
                var button = bar.FindControl<Button>(name)!;
                win.MouseMove(button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), win)!.Value);
                ArtistAboutSheetTests.Pump(10);
                Assert.True(button.IsPointerOver, name);
                var m = button.RenderTransform?.Value ?? Matrix.Identity;
                Assert.Equal(1, m.M11, 3);
                Assert.Equal(1, m.M22, 3);
            }
        }
        finally { win.Close(); }
    }

    /// <summary>Opt-in pictures (NOCTIS_TEST_SKIA=1, NOCTIS_SELBAR_SHOTS=folder): the Songs page
    /// with the bar over the island, Dark and Light.</summary>
    [AvaloniaTheory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void Shots_BarOverTheIsland(string variant)
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_SELBAR_SHOTS");
        Assert.SkipUnless(HeadlessTestApp.RealRendering && !string.IsNullOrEmpty(dir), "set NOCTIS_TEST_SKIA=1 and NOCTIS_SELBAR_SHOTS");
        Directory.CreateDirectory(dir!);
        var theme = variant == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
        using var b = LyricsPanelDockTests.Start(new LyricsPanelDockTests.MemorySettingsPersistence(), 1366, 768, theme);
        Play(b);
        ShowBar(b, "songs");
        ArtistAboutSheetTests.Pump(400);
        b.Window.CaptureRenderedFrame()!.Save(Path.Combine(dir!, $"selbar-{variant}.png"));
    }
}
