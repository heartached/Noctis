using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-08: "In fullscreen lyrics and cover flow mode the cursor would disappear after a few
/// sec of inactivity." The window's real cursor (what Avalonia hands the platform) is read back
/// from its presentation source; time is moved on by hand and the idle timer fired directly.
/// </summary>
public class FullScreenPointerIdleTests
{
    private sealed class Rig : IDisposable
    {
        public required Window Win;
        public required Border Page;
        public required Button Line;
        public required Button Line2;
        public required Button Island;
        public required Button Sidebar;
        public required TextBox Box;
        public FullScreenPointerIdle Idle = null!;
        public long Now = 1_000;
        public bool Applies = true;
        public bool Active = true;

        /// <summary>Rests past the idle time and lets the timer fire.</summary>
        public void Rest(long ms = 3_100)
        {
            Now += ms;
            Idle.FireTimerForTests();
            Dispatcher.UIThread.RunJobs();
        }

        public Point Center(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), Win)!.Value;

        public void MoveTo(Control c, double dx = 0)
        {
            Win.MouseMove(Center(c) + new Point(dx, 0));
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            Idle.Dispose();
            Win.Close();
        }
    }

    private static Rig Make()
    {
        var hand = new Cursor(StandardCursorType.Hand);
        Button Btn(string text, double height = 80) => new()
        {
            Content = text, Height = height, Cursor = hand, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var line = Btn("lyric line");
        var line2 = Btn("next line");
        var island = Btn("island");
        FullScreenPointerIdle.SetKeepsPointer(island, true);
        var box = new TextBox { Height = 40 };
        var page = new Border
        {
            Background = Avalonia.Media.Brushes.Transparent,
            Child = new StackPanel { Children = { line, line2, island, box } },
        };
        Grid.SetColumn(page, 1);
        var sidebar = Btn("sidebar", 400);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("200,*"), Children = { sidebar, page } };
        var win = new Window { Width = 1000, Height = 600, Content = grid };
        var rig = new Rig { Win = win, Page = page, Line = line, Line2 = line2, Island = island, Sidebar = sidebar, Box = box };
        win.Show();
        win.WindowState = WindowState.FullScreen;
        rig.Idle = new FullScreenPointerIdle(win, () => rig.Applies, v => ReferenceEquals(v, page),
            clock: () => rig.Now, isActive: () => rig.Active);
        Dispatcher.UIThread.RunJobs();
        return rig;
    }

    /// <summary>The cursor Avalonia last handed the platform for this window.</summary>
    internal static string PlatformCursor(Window w)
    {
        var source = typeof(TopLevel).GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(w)!;
        return source.GetType().GetField("_cursor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(source)?.ToString() ?? "Arrow";
    }

    [AvaloniaFact]
    public void RestingOnThePage_HidesThePointer_AndAMoveBringsItBackAtOnce()
    {
        using var r = Make();
        r.MoveTo(r.Line);
        Assert.Equal("Hand", PlatformCursor(r.Win));
        Assert.True(r.Idle.IsTimerRunning);

        r.Rest(1_500);
        Assert.False(r.Idle.IsPointerHidden);
        r.Rest(1_600);
        Assert.True(r.Idle.IsPointerHidden);
        Assert.Equal("None", PlatformCursor(r.Win));
        Assert.False(r.Idle.IsTimerRunning); // nothing runs while hidden

        // Windows repeats a move at the same spot: not a move.
        r.MoveTo(r.Line);
        Assert.True(r.Idle.IsPointerHidden);

        r.MoveTo(r.Line, dx: 3);
        Assert.False(r.Idle.IsPointerHidden);
        Assert.Equal("Hand", PlatformCursor(r.Win));
        // The line's own cursor is untouched underneath.
        Assert.Equal(StandardCursorType.Hand.ToString(), r.Line.Cursor!.ToString());
        Assert.True(r.Idle.IsTimerRunning);
    }

    [AvaloniaFact]
    public void ButtonsAndTheWheel_BringItBack()
    {
        using var r = Make();
        r.MoveTo(r.Line);
        r.Rest();
        Assert.True(r.Idle.IsPointerHidden);
        r.Win.MouseWheel(r.Center(r.Line), new Vector(0, -1));
        Dispatcher.UIThread.RunJobs();
        Assert.False(r.Idle.IsPointerHidden);
        Assert.Equal("Hand", PlatformCursor(r.Win));

        r.Rest();
        Assert.True(r.Idle.IsPointerHidden);
        r.Win.MouseDown(r.Center(r.Line), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.False(r.Idle.IsPointerHidden);
        r.Win.MouseUp(r.Center(r.Line), MouseButton.Left);
    }

    [AvaloniaFact]
    public void NotFullScreen_OrPageOrSettingOff_NeverHides()
    {
        using var r = Make();
        r.Win.WindowState = WindowState.Normal;
        Dispatcher.UIThread.RunJobs();
        r.MoveTo(r.Line);
        Assert.False(r.Idle.IsTimerRunning);
        r.Rest(10_000);
        Assert.False(r.Idle.IsPointerHidden);

        r.Win.WindowState = WindowState.FullScreen;
        r.Applies = false; // another page, or the setting off
        r.Idle.Sync();
        r.MoveTo(r.Line, dx: 2);
        r.Rest(10_000);
        Assert.False(r.Idle.IsPointerHidden);
        Assert.Equal("Hand", PlatformCursor(r.Win));
    }

    [AvaloniaFact]
    public void ComesBack_WhenFullScreenEnds_ThePageChanges_OrTheWindowGoesInactive()
    {
        using var r = Make();
        void HideIt(double dx)
        {
            r.MoveTo(r.Line, dx);
            r.Rest();
            Assert.True(r.Idle.IsPointerHidden);
            Assert.Equal("None", PlatformCursor(r.Win));
        }

        HideIt(1);
        r.Win.WindowState = WindowState.Normal; // F11 / Esc / Exit full screen
        Dispatcher.UIThread.RunJobs();
        Assert.False(r.Idle.IsPointerHidden);
        Assert.Equal("Hand", PlatformCursor(r.Win));

        r.Win.WindowState = WindowState.FullScreen;
        Dispatcher.UIThread.RunJobs();
        HideIt(2);
        r.Applies = false; // left the lyrics page / Cover Flow (MainWindow syncs on CurrentView)
        r.Idle.Sync();
        Assert.False(r.Idle.IsPointerHidden);
        Assert.Equal("Hand", PlatformCursor(r.Win));

        r.Applies = true;
        r.Idle.Sync();
        HideIt(3);
        r.Active = false; // Alt+Tab, a dialog window (the Deactivated event syncs)
        r.Idle.Sync();
        Assert.False(r.Idle.IsPointerHidden);
        Assert.Equal("Hand", PlatformCursor(r.Win));
        r.Rest(10_000);
        Assert.False(r.Idle.IsPointerHidden);
    }

    [AvaloniaFact]
    public void RestingOnTheControls_KeepsIt()
    {
        using var r = Make();
        // The island (marked inside the page) and the sidebar (outside the page).
        r.MoveTo(r.Island);
        r.Rest();
        Assert.False(r.Idle.IsPointerHidden);
        r.Rest();
        Assert.False(r.Idle.IsPointerHidden);
        r.MoveTo(r.Sidebar);
        r.Rest();
        Assert.False(r.Idle.IsPointerHidden);
        // Back on the page: hides.
        r.MoveTo(r.Line2);
        r.Rest();
        Assert.True(r.Idle.IsPointerHidden);
    }

    [AvaloniaFact]
    public void AHeldButton_ADrag_KeepsIt_UntilLetGo()
    {
        using var r = Make();
        r.MoveTo(r.Line);
        r.Win.MouseDown(r.Center(r.Line), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        r.Rest();
        Assert.False(r.Idle.IsPointerHidden);
        r.Win.MouseUp(r.Center(r.Line), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        r.Rest();
        Assert.True(r.Idle.IsPointerHidden);
    }

    [AvaloniaFact]
    public void ATextBoxWithFocus_KeepsIt()
    {
        using var r = Make();
        r.MoveTo(r.Line);
        r.Box.Focus();
        Dispatcher.UIThread.RunJobs();
        r.Rest();
        Assert.False(r.Idle.IsPointerHidden);
        r.Line.Focus();
        Dispatcher.UIThread.RunJobs();
        r.Rest();
        Assert.True(r.Idle.IsPointerHidden);
        // Focus moving into a text box (Tab, a shortcut) brings it back.
        r.Box.Focus(NavigationMethod.Tab);
        Dispatcher.UIThread.RunJobs();
        Assert.False(r.Idle.IsPointerHidden);
    }

    [AvaloniaFact]
    public void AnOpenMenuOrTooltip_KeepsIt_AndAMenuOpenedFromTheKeyboardBringsItBack()
    {
        using var r = Make();
        r.MoveTo(r.Line);
        r.Rest();
        Assert.True(r.Idle.IsPointerHidden);

        // A menu opened from the keyboard (menu key / Shift+F10) while hidden.
        var flyout = new Flyout { Content = new TextBlock { Text = "menu" } };
        FlyoutBase.SetAttachedFlyout(r.Line, flyout);
        FlyoutBase.ShowAttachedFlyout(r.Line);
        Dispatcher.UIThread.RunJobs();
        Assert.True(flyout.IsOpen);
        Assert.False(r.Idle.IsPointerHidden);
        Assert.NotEqual("None", PlatformCursor(r.Win));
        // Open: stays however long it rests.
        r.Rest();
        r.Rest();
        Assert.False(r.Idle.IsPointerHidden);
        flyout.Hide();
        Dispatcher.UIThread.RunJobs();
        r.Rest();
        Assert.True(r.Idle.IsPointerHidden);

        // A tooltip showing.
        r.MoveTo(r.Line, dx: 4);
        ToolTip.SetTip(r.Line, "tip");
        ToolTip.SetIsOpen(r.Line, true);
        Dispatcher.UIThread.RunJobs();
        r.Rest();
        Assert.False(r.Idle.IsPointerHidden);
        ToolTip.SetIsOpen(r.Line, false);
        Dispatcher.UIThread.RunJobs();
        r.Rest();
        Assert.True(r.Idle.IsPointerHidden);
    }

    /// <summary>The lyrics scroll on under a hidden, still pointer: the next line (its own hand
    /// cursor) arriving under it must not bring a hand back.</summary>
    [AvaloniaFact]
    public void ContentMovingUnderTheHiddenPointer_StaysHidden()
    {
        using var r = Make();
        r.MoveTo(r.Line);
        r.Rest();
        Assert.Equal("None", PlatformCursor(r.Win));
        r.Line.IsVisible = false; // the next line moves up under the pointer
        for (var i = 0; i < 5; i++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(r.Line2.IsPointerOver);
        Assert.True(r.Idle.IsPointerHidden);
        Assert.Equal("None", PlatformCursor(r.Win));
        // And the first move after it shows the hand of what is there now.
        r.MoveTo(r.Line2, dx: 5);
        Assert.Equal("Hand", PlatformCursor(r.Win));
    }

    // ── The Settings row ───────────────────────────────────────────────────────

    private sealed class NoOpPlayHistory : Noctis.Services.IPlayHistoryService
    {
        public IReadOnlyList<Noctis.Models.PlayHistoryEvent> Events => Array.Empty<Noctis.Models.PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Noctis.Models.Track track) { }
        public void RecordSkip(Noctis.Models.Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    /// <summary>Settings > Lyrics: the switch sits right under "Hide the Player Island in Full
    /// Screen", on by default. Picture: NOCTIS_TEST_SKIA=1 and NOCTIS_POINTER_SHOTS_DIR set.</summary>
    [AvaloniaFact]
    public async Task SettingsRow_UnderHideTheIsland_OnByDefault()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var vm = new SettingsViewModel(new Noctis.Services.PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        var view = new SettingsView { DataContext = vm };
        var win = new Window
        {
            Width = 1100, Height = 1300, Content = view, RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#141414")),
        };
        win.Show();
        try
        {
            vm.SelectedSettingsTab = SettingsViewModel.TabLyrics;
            ArtistOverviewShotsTests.Pump(900);
            Control Toggle(string key) => view.GetVisualDescendants().OfType<Noctis.Controls.LottieToggle>()
                .Single(t => Avalonia.Automation.AutomationProperties.GetName(t) == Noctis.Localization.Loc.Instance[key]);
            var island = Toggle("Settings.LyricsFullScreenHideIsland");
            var pointer = Toggle("Settings.FullScreenHidePointer");
            var rows = island.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"))
                .GetVisualParent()!.GetVisualChildren().ToList();
            var islandRow = island.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"));
            var pointerRow = pointer.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"));
            Assert.Equal(rows.IndexOf(islandRow) + 1, rows.IndexOf(pointerRow));
            Assert.True(((Noctis.Controls.LottieToggle)pointer).IsChecked);

            var dir = Environment.GetEnvironmentVariable("NOCTIS_POINTER_SHOTS_DIR");
            if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
            Directory.CreateDirectory(dir);
            pointerRow.BringIntoView();
            ArtistOverviewShotsTests.Pump(400);
            var top = islandRow.TranslatePoint(new Point(0, 0), win)!.Value;
            var bottom = pointerRow.TranslatePoint(new Point(pointerRow.Bounds.Width, pointerRow.Bounds.Height), win)!.Value;
            var full = Path.Combine(dir, "_settings-full.png");
            win.CaptureRenderedFrame()!.Save(full);
            ArtistOverviewShotsTests.Crop(full, Path.Combine(dir, "Settings Lyrics full screen pointer row.png"),
                new SkiaSharp.SKRectI((int)top.X - 14, (int)top.Y - 14, (int)bottom.X + 14, (int)bottom.Y + 14));
            File.Delete(full);
        }
        finally { win.Close(); }
    }

    // ── The real shell ─────────────────────────────────────────────────────────

    /// <summary>MainWindow wires it to full screen, the lyrics page, the Settings sheet and the
    /// setting (Settings > Lyrics, on by default).</summary>
    [AvaloniaFact]
    public void MainWindow_LyricsPageInFullScreen_HidesThePointer_PerTheSetting()
    {
        long now = 1_000;
        FullScreenPointerIdle.ClockForTests = () => now;
        try
        {
            using var s = SidebarAutoHideTests.Start(() => new Noctis.Models.AppSettings(),
                w => w.DataTemplates.Insert(0, new Noctis.Controls.CachedViewLocator(new Dictionary<Type, Func<Control>>
                {
                    [typeof(LyricsViewModel)] = () => new LyricsView(),
                })));
            var w = s.Window;
            var idle = w.PointerIdle!;
            Assert.True(s.Vm.Settings.FullScreenHideIdlePointer);
            void Rest() { now += 3_100; idle.FireTimerForTests(); ArtistAboutSheetTests.Pump(); }

            // Windowed lyrics page: never.
            s.Vm.ToggleLyricsCommand.Execute(null);
            ArtistAboutSheetTests.PumpFor(300);
            Assert.True(s.Vm.IsLyricsViewActive);
            s.Move(900);
            Rest();
            Assert.False(idle.IsPointerHidden);

            // Full screen on the lyrics page: hides; a move shows it.
            w.WindowState = WindowState.FullScreen;
            ArtistAboutSheetTests.PumpFor(300);
            s.Move(901, 300);
            Rest();
            var chain = string.Join(" < ", ((Visual)w.InputHitTest(new Point(901, 300))!).GetSelfAndVisualAncestors().Select(v => v.GetType().Name + "#" + (v as Control)?.Name));
            Assert.True(idle.IsPointerHidden, $"held by: {idle.HeldBy()} chain {chain}");
            Assert.Equal("None", PlatformCursor(w));
            s.Move(905, 300);
            Assert.False(idle.IsPointerHidden);

            // The Settings sheet over it: back at once, and stays.
            Rest();
            Assert.True(idle.IsPointerHidden);
            s.Vm.IsSettingsModalOpen = true;
            ArtistAboutSheetTests.Pump();
            Assert.False(idle.IsPointerHidden);
            Rest();
            Assert.False(idle.IsPointerHidden);
            s.Vm.IsSettingsModalOpen = false;
            ArtistAboutSheetTests.PumpFor(800); // the sheet's close animation

            // The setting off: back at once, and never again until it is on.
            Rest();
            Assert.True(idle.IsPointerHidden, $"after the sheet, held by: {idle.HeldBy()}, focus {w.FocusManager?.GetFocusedElement()}");
            s.Vm.Settings.FullScreenHideIdlePointer = false;
            ArtistAboutSheetTests.Pump();
            Assert.False(idle.IsPointerHidden);
            Rest();
            Assert.False(idle.IsPointerHidden);
            s.Vm.Settings.FullScreenHideIdlePointer = true;
            ArtistAboutSheetTests.Pump();

            // Leaving the page: back.
            Rest();
            Assert.True(idle.IsPointerHidden);
            s.Vm.ToggleLyricsCommand.Execute(null);
            ArtistAboutSheetTests.PumpFor(300);
            Assert.False(s.Vm.IsLyricsViewActive);
            Assert.False(idle.IsPointerHidden);
            Assert.NotEqual("None", PlatformCursor(w));
            Rest();
            Assert.False(idle.IsPointerHidden);
        }
        finally
        {
            FullScreenPointerIdle.ClockForTests = null;
        }
    }
}
