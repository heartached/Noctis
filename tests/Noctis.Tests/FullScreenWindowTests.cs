using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Noctis.Models;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #289 (SvenL7): "Open in full screen", and the window's own buttons while it is full
/// screen (no title bar there). The whole shell, started the way the app starts it.
/// </summary>
public class FullScreenWindowTests
{
    private static AppSettings Placed(string state = "Normal", bool fullScreen = false, bool autoHide = false) => new()
    {
        WindowX = 100, WindowY = 120, WindowWidth = 1000, WindowHeight = 700,
        MainWindowState = state, OpenInFullScreen = fullScreen, SidebarAutoHide = autoHide,
    };

    private static void Pump(int ms = 0)
    {
        if (ms > 0) ArtistAboutSheetTests.PumpFor(ms);
        else ArtistAboutSheetTests.Pump();
    }

    /// <summary>The full-screen key: F11, or Control+Command+F on macOS (Shortcuts: a Mac
    /// keyboard's F11 is volume up).</summary>
    private static void PressFullScreenKey(MainWindow w)
    {
        if (OperatingSystem.IsMacOS()) w.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Meta | RawInputModifiers.Control);
        else w.KeyPressQwerty(PhysicalKey.F11, RawInputModifiers.None);
    }

    private static void ToggleFullScreen(MainWindow w) =>
        typeof(MainWindow).GetMethod("ToggleFullScreen", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, null);

    /// <summary>Where Windows puts a full-screen window: the whole monitor. Headless windows do
    /// not move by themselves, so the test moves it, as the platform's reports would.</summary>
    private static void CoverTheScreen(MainWindow w)
    {
        w.Position = new PixelPoint(0, 0);
        w.Width = 1920;
        w.Height = 1080;
        Pump(100);
        Assert.Equal((0, 0, 1920d, 1080d), (w.Position.X, w.Position.Y, w.Bounds.Width, w.Bounds.Height));
    }

    [AvaloniaTheory]
    [InlineData("Normal")]
    [InlineData("Maximized")]
    public void OpenInFullScreen_OpensFullScreen_AndLeavingIt_ReturnsToTheSavedState(string saved)
    {
        using var s = SidebarAutoHideTests.Start(() => Placed(saved, fullScreen: true));
        Assert.Equal(WindowState.FullScreen, s.Window.WindowState);
        Assert.True(s.Vm.Settings.OpenInFullScreen);

        s.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); // Esc leaves full screen
        Pump();
        Assert.Equal(Enum.Parse<WindowState>(saved), s.Window.WindowState);
    }

    [AvaloniaFact]
    public void OpenInFullScreen_Off_OpensInTheSavedState()
    {
        using var s = SidebarAutoHideTests.Start(() => Placed("Maximized"));
        Assert.Equal(WindowState.Maximized, s.Window.WindowState);
    }

    /// <summary>The launch path (App: placement read from settings.json before the window shows).</summary>
    [AvaloniaFact]
    public void OpenInFullScreen_IsApplied_BeforeTheWindowShows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "noctis-fs-launch-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"),
                """{"windowX":100,"windowY":120,"windowWidth":1000,"windowHeight":700,"mainWindowState":"Maximized","openInFullScreen":true}""");
            WindowState? beforeShow = null;
            using var s = SidebarAutoHideTests.Start(() => Placed("Maximized", fullScreen: true), w =>
            {
                w.RestoreWindowPlacementAtLaunch(dir);
                beforeShow = w.WindowState;
            });
            Assert.Equal(WindowState.FullScreen, beforeShow);
            Assert.Equal(WindowState.FullScreen, s.Window.WindowState);
            s.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump();
            Assert.Equal(WindowState.Maximized, s.Window.WindowState);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>The frame is the saved title bar style's before the saved size is applied: merged
    /// later, the caption's height was added to the window at every start (live 12-16).</summary>
    [AvaloniaTheory]
    [InlineData("Windows", true)]
    [InlineData("Default", false)]
    public void TitleBarStyle_IsApplied_BeforeTheSavedSize(string style, bool extended)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the Windows style is offered on Windows only");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-tb-launch-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"),
                $$"""{"windowX":100,"windowY":120,"windowWidth":1000,"windowHeight":700,"mainWindowState":"Normal","titleBarStyle":"{{style}}"}""");
            bool? extendedAtSize = null, extendedBeforeShow = null;
            using var s = SidebarAutoHideTests.Start(() => Placed("Normal"), w =>
            {
                w.PropertyChanged += (_, e) =>
                {
                    if (e.Property == Avalonia.Layout.Layoutable.HeightProperty) extendedAtSize ??= w.ExtendClientAreaToDecorationsHint;
                };
                w.RestoreWindowPlacementAtLaunch(dir);
                extendedBeforeShow = w.ExtendClientAreaToDecorationsHint;
            });
            Assert.Equal(extended, extendedAtSize);
            Assert.Equal(extended, extendedBeforeShow);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>Closed while full screen (F11, or opened so): what is saved is the window's
    /// normal place and size and the state leaving full screen returns to, never the full-screen
    /// rectangle; turning the setting off then opens it there.</summary>
    [AvaloniaTheory]
    [InlineData("Normal", true)]
    [InlineData("Maximized", true)]
    [InlineData("Normal", false)] // F11 pressed, then closed
    public void ClosedInFullScreen_KeepsTheNormalPlacement(string saved, bool openFullScreen)
    {
        var s = SidebarAutoHideTests.Start(() => Placed(saved, fullScreen: openFullScreen));
        try
        {
            if (!openFullScreen)
            {
                PressFullScreenKey(s.Window);
                Pump();
            }
            Assert.Equal(WindowState.FullScreen, s.Window.WindowState);
            CoverTheScreen(s.Window);
            s.Window.Close();
            Pump();
            var settings = s.Vm.Settings.GetSettings();
            Assert.Equal((100d, 120d, 1000d, 700d, saved),
                (settings.WindowX, settings.WindowY, settings.WindowWidth, settings.WindowHeight, settings.MainWindowState));
        }
        finally
        {
            s.Dispose();
        }
    }

    [AvaloniaFact]
    public void StartedMinimizedToTheTray_GoesFullScreen_WhenFirstShown()
    {
        var was = App.StartMinimizedAtLogin;
        App.StartMinimizedAtLogin = true;
        try
        {
            using var s = SidebarAutoHideTests.Start(() => Placed("Maximized", fullScreen: true),
                w => w.WindowState = WindowState.Minimized); // what App does for a login launch
            Assert.Equal(WindowState.Minimized, s.Window.WindowState);
            typeof(MainWindow).GetMethod("ShowFromTray", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s.Window, null);
            Pump();
            Assert.Equal(WindowState.FullScreen, s.Window.WindowState);
            ToggleFullScreen(s.Window);
            Assert.Equal(WindowState.Maximized, s.Window.WindowState);
        }
        finally
        {
            App.StartMinimizedAtLogin = was;
        }
    }

    /// <summary>Minimized from full screen or maximized (the taskbar button, Win+D; with
    /// "Minimize to tray" it goes to the tray), then brought back from the tray: it came back
    /// as a normal window, full screen lost.</summary>
    [AvaloniaTheory]
    [InlineData("FullScreen")]
    [InlineData("Maximized")]
    [InlineData("Normal")]
    public void BroughtBackFromMinimized_ComesBackAsItWas(string state)
    {
        using var s = SidebarAutoHideTests.Start(() => Placed());
        var before = Enum.Parse<WindowState>(state);
        if (before == WindowState.FullScreen) ToggleFullScreen(s.Window);
        else s.Window.WindowState = before;
        Pump();
        s.Window.WindowState = WindowState.Minimized;
        Pump();
        typeof(MainWindow).GetMethod("ShowFromTray", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s.Window, null);
        Pump();
        Assert.Equal(before, s.Window.WindowState);
        if (before == WindowState.FullScreen)
        {
            ToggleFullScreen(s.Window); // and leaving full screen still returns to normal
            Assert.Equal(WindowState.Normal, s.Window.WindowState);
        }
    }

    [AvaloniaFact]
    public void WindowButtons_OnlyInFullScreen_ShownAtFirst_ThenAtTheTopEdge()
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "macOS full screen keeps its own title bar: no FullScreenCaption (MainWindow, GitHub #289)");
        using var s = SidebarAutoHideTests.Start(() => Placed());
        var edge = s.Window.FindControl<Border>("FullScreenRevealEdge")!;
        var bar = s.Window.FindControl<Border>("FullScreenCaption")!;
        Assert.Equal(WindowState.Normal, s.Window.WindowState);
        Assert.False(edge.IsVisible);
        Assert.False(bar.IsVisible);
        s.Window.MouseMove(new Point(700, 1)); // the top edge does nothing in a normal window
        Pump(600);
        Assert.False(bar.IsVisible);

        PressFullScreenKey(s.Window);
        Pump(300);
        Assert.Equal(WindowState.FullScreen, s.Window.WindowState);
        Assert.True(edge.IsVisible);
        Assert.True(bar.IsVisible, "full screen starts with the window buttons shown");
        Assert.Contains("revealed", bar.Classes);
        Assert.Equal(1, bar.Opacity); // slid down and faded in

        s.Window.MouseMove(new Point(500, 400));
        Pump(3000); // past the first showing
        Assert.False(bar.IsVisible, "the buttons go away after a moment");

        s.Window.MouseMove(new Point(700, 1)); // the top edge brings them back
        Pump(300);
        Assert.True(bar.IsVisible);
        Assert.Equal(1, bar.Opacity);
        Assert.True(bar.IsHitTestVisible);

        // Onto them (they stay) and click Exit full screen.
        var exit = s.Window.FindControl<Button>("ExitFullScreenButton")!;
        var p = exit.TranslatePoint(new Point(exit.Bounds.Width / 2, exit.Bounds.Height / 2), s.Window)!.Value;
        s.Window.MouseMove(p);
        Pump(700);
        Assert.True(bar.IsVisible, "the buttons stay while the pointer is on them");
        s.Window.MouseDown(p, MouseButton.Left);
        s.Window.MouseUp(p, MouseButton.Left);
        Pump(300);
        Assert.Equal(WindowState.Normal, s.Window.WindowState);
        Assert.False(edge.IsVisible);
        Assert.False(bar.IsVisible);
    }

    [AvaloniaFact]
    public void CloseButton_ClosesTheWindow_LikeTheTitleBarButton()
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "macOS full screen keeps its own title bar: no FullScreenCaption (MainWindow, GitHub #289)");
        using var s = SidebarAutoHideTests.Start(() => Placed(fullScreen: true));
        var closing = 0;
        s.Window.Closing += (_, e) =>
        {
            closing++;
            Assert.Equal(WindowCloseReason.WindowClosing, e.CloseReason); // what close-to-tray intercepts
            e.Cancel = true;
        };
        Pump(300);
        var close = s.Window.FindControl<Button>("FullScreenCloseButton")!;
        Assert.True(close.IsEffectivelyVisible);
        var p = close.TranslatePoint(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2), s.Window)!.Value;
        s.Window.MouseMove(p);
        Pump();
        s.Window.MouseDown(p, MouseButton.Left);
        s.Window.MouseUp(p, MouseButton.Left);
        Pump();
        Assert.Equal(1, closing);
    }

    /// <summary>GitHub #290 next to #289: "Hide sidebar until hover" in a window opened full screen.</summary>
    [AvaloniaFact]
    public void OpenInFullScreen_WithHideSidebarUntilHover_HidesTheSidebar()
    {
        using var s = SidebarAutoHideTests.Start(() => Placed("Maximized", fullScreen: true, autoHide: true));
        Assert.Equal(WindowState.FullScreen, s.Window.WindowState);
        Assert.True(s.Vm.IsSidebarHidden);
        Assert.False(s.Rail.IsVisible);
        Assert.Equal(0, s.Page.Margin.Left);
        s.Move(0);
        Pump(900);
        Assert.True(s.Rail.IsVisible);
        s.Move(800);
        Pump(900);
        Assert.False(s.Rail.IsVisible);
    }
}
