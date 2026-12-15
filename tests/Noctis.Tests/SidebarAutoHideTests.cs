using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
/// GitHub #290 (SvenL7, v1.7.4): with "Hide sidebar until hover" on, the sidebar stopped
/// hiding "as soon as you left-click on a page within the sidebar". The whole shell, its real
/// sidebar and edge strip, driven by the headless mouse.
/// </summary>
public class SidebarAutoHideTests
{
    internal sealed class StoredSettings(Func<AppSettings> make) : TestPersistenceService
    {
        public override Task<AppSettings> LoadSettingsAsync() => Task.FromResult(make());
        public override Task<List<Playlist>> LoadPlaylistsAsync() =>
            Task.FromResult(new List<Playlist> { new() { Name = "Road trip" } });
    }

    internal sealed class Shell : IDisposable
    {
        public required MainWindow Window;
        public required MainWindowViewModel Vm;
        public required ServiceProvider Provider;
        public required IServiceProvider? Previous;
        public Border Edge => Window.FindControl<Border>("SidebarRevealEdge")!;
        public Border Rail => Window.FindControl<Border>("SidebarWrapper")!;
        public DockPanel Page => Window.FindControl<DockPanel>("RootPanel")!;

        public void Move(double x, double y = 400)
        {
            Window.MouseMove(new Point(x, y));
            ArtistAboutSheetTests.Pump();
        }

        public void Click(Point p)
        {
            Window.MouseMove(p);
            ArtistAboutSheetTests.Pump();
            Window.MouseDown(p, MouseButton.Left);
            ArtistAboutSheetTests.Pump();
            Window.MouseUp(p, MouseButton.Left);
            ArtistAboutSheetTests.Pump();
        }

        /// <summary>The middle of a shown control, in window coordinates.</summary>
        public Point CenterOf(Visual v) =>
            v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), Window)!.Value;

        /// <summary>The rows of one of the sidebar's lists (NavList: Home, Songs, Albums ...;
        /// PlaylistList) that are on screen.</summary>
        public List<ListBoxItem> Rows(string list = "NavList") => Rail.GetVisualDescendants().OfType<ListBox>()
            .Where(l => l.Name == list && l.IsEffectivelyVisible)
            .SelectMany(l => l.GetVisualDescendants().OfType<ListBoxItem>())
            .Where(i => i.IsEffectivelyVisible && i.Bounds.Height > 0)
            .ToList();

        public ListBoxItem NavRow(string key) => Rows().First(r => r.DataContext is NavItem n && n.Key == key);

        public void Dispose()
        {
            if (Window.PlatformImpl != null) Window.Close(); // a test may have closed it
            ArtistAboutSheetTests.Pump();
            App.Services = Previous!;
            Provider.Dispose();
        }
    }

    /// <summary>Starts the shell the way the app does, with these stored settings, and waits
    /// for the end of start-up (where the sidebar is wired).</summary>
    internal static Shell Start(Func<AppSettings> settings, Action<MainWindow>? beforeShow = null)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var services = new ServiceCollection();
        typeof(App).Assembly.GetType("Noctis.Program")!
            .GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        services.AddSingleton<IAudioPlayer>(new FakeAudioPlayer());
        services.AddSingleton<ILibraryService>(new FakeLibraryService());
        services.AddSingleton<IPersistenceService>(new StoredSettings(settings));
        var provider = services.BuildServiceProvider();
        var previous = App.Services;
        App.Services = provider;
        var vm = provider.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow(vm) { Width = 1400, Height = 900 };
        window.DataTemplates.Insert(0, new CachedViewLocator(new Dictionary<Type, Func<Control>>
        {
            [typeof(HomeViewModel)] = () => new HomeView(),
        }));
        var shell = new Shell { Window = window, Vm = vm, Provider = provider, Previous = previous };
        beforeShow?.Invoke(window);
        window.Show();
        // It used to wait for "the edge strip shows, or auto-hide is off", and auto-hide is off
        // until the settings are read: on a busy machine the wait ended at once and the test
        // checked a shell that had not loaded its settings yet (12-14).
        ArtistAboutSheetTests.PumpUntilStartedUp(window);
        ArtistAboutSheetTests.PumpFor(200);
        return shell;
    }

    private static Shell StartHidden() => Start(() => new AppSettings { SidebarAutoHide = true });

    /// <summary>Waits out the strip's close grace (300 ms) and the rail's slide.</summary>
    private static void Settle() => ArtistAboutSheetTests.PumpFor(900);

    /// <summary>Frames until the rail is on its way in (wider than nothing, short of its width).
    /// A fixed 60 ms wait overshot the whole 240 ms slide on a loaded machine (12-14: one run in
    /// 15 on one core, the rail already 60 wide).</summary>
    private static void CatchMidSlide(Shell s)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < deadline
               && !(s.Rail.Bounds.Width > 0 && s.Rail.Bounds.Width < SidebarEdgePeek.RailWidth))
        {
            ArtistAboutSheetTests.Pump(1);
            Thread.Sleep(1);
        }
    }

    private static void AssertTuckedAway(Shell s, string because)
    {
        Assert.True(s.Vm.IsSidebarHidden, because + ": the setting's hidden state was lost");
        Assert.False(s.Rail.IsVisible,
            $"{because} (focus inside the sidebar: {s.Rail.IsKeyboardFocusWithin}, focused: {s.Window.FocusManager?.GetFocusedElement()})");
        Assert.Equal(0, s.Page.Margin.Left);
    }

    [AvaloniaTheory]
    [InlineData("other page")]   // the report: a click on a page in the sidebar
    [InlineData("same page")]    // the page that is already open
    [InlineData("playlist")]     // a playlist in the sidebar
    [InlineData("settings")]     // opens a sheet over the page
    [InlineData("back")]         // the rail's Back button
    [InlineData("mid-slide")]    // a click while the sidebar is still sliding in
    [InlineData("drag")]         // pressed in the sidebar, released on the page
    public void ClickInThePeekingSidebar_ItStillHidesWhenThePointerLeaves_AndPeeksAgain(string click)
    {
        using var s = StartHidden();
        AssertTuckedAway(s, "hidden at start-up");

        var wentBack = false;
        if (click == "back") // as a detail page (an album, an artist) shows it
            s.Vm.TopBar.ShowBackButton("Back", new CommunityToolkit.Mvvm.Input.RelayCommand(() => wentBack = true));

        s.Move(0); // the left edge
        if (click == "mid-slide") CatchMidSlide(s);
        else Settle();
        Assert.True(s.Rail.IsVisible, "the left edge must bring the sidebar");

        var before = s.Vm.CurrentView;
        switch (click)
        {
            case "other page":
                s.Click(new Point(30, s.CenterOf(s.NavRow("songs")).Y));
                Assert.NotSame(before, s.Vm.CurrentView); // the click navigated
                break;
            case "mid-slide":
                Assert.True(s.Rail.Bounds.Width < SidebarEdgePeek.RailWidth, $"not mid-slide: {s.Rail.Bounds.Width}");
                s.Click(new Point(s.Rail.Bounds.Width / 2, s.CenterOf(s.NavRow("songs")).Y));
                break;
            case "same page":
                s.Click(new Point(30, s.CenterOf(s.Rows().First(r => r.IsSelected)).Y));
                Assert.Same(before, s.Vm.CurrentView);
                break;
            case "playlist":
                var playlist = s.Rows("PlaylistList").First();
                s.Click(new Point(30, s.CenterOf(playlist).Y));
                Assert.IsType<PlaylistViewModel>(s.Vm.CurrentView);
                break;
            case "settings":
                s.Click(new Point(30, s.CenterOf(s.NavRow("settings")).Y));
                Assert.True(s.Vm.IsSettingsModalOpen);
                break;
            case "back":
                var back = s.Rail.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("rail-action"));
                Assert.True(back.IsEffectivelyEnabled, "Back has nowhere to go");
                s.Click(new Point(30, s.CenterOf(back).Y));
                Assert.True(wentBack);
                break;
            case "drag":
                var p = new Point(30, s.CenterOf(s.NavRow("songs")).Y);
                s.Window.MouseMove(p);
                s.Window.MouseDown(p, MouseButton.Left);
                ArtistAboutSheetTests.Pump();
                s.Window.MouseMove(new Point(400, 400), RawInputModifiers.LeftMouseButton);
                ArtistAboutSheetTests.Pump();
                s.Window.MouseMove(new Point(800, 400), RawInputModifiers.LeftMouseButton);
                ArtistAboutSheetTests.Pump();
                s.Window.MouseUp(new Point(800, 400), MouseButton.Left);
                ArtistAboutSheetTests.Pump();
                break;
        }

        s.Move(800); // away onto the page
        Settle();
        AssertTuckedAway(s, $"after a {click} click in the sidebar the pointer left it");
        if (click == "settings")
        {
            // The sheet covers the whole window, the edge strip too (as it covers a shown sidebar).
            s.Vm.CloseSettingsCommand.Execute(null);
            Settle();
        }

        s.Move(0); // and the next hover still brings it
        Settle();
        Assert.True(s.Rail.IsVisible, "the next touch of the edge must bring the sidebar again");
        s.Move(800);
        Settle();
        AssertTuckedAway(s, "second round");
    }

    /// <summary>GitHub #290 (2): "after a restart it behaves as if the setting were off". Every
    /// start-up shape and way back to the window ends with the sidebar hidden, the page at full
    /// width, and the left edge still bringing the sidebar in and out.</summary>
    [AvaloniaTheory]
    [InlineData("normal")]
    [InlineData("maximized")]
    [InlineData("full screen")]       // "Open in full screen" (#289)
    [InlineData("F11")]               // the reporter's F11, then back
    [InlineData("interface 150%")]
    [InlineData("interface 60%")]
    [InlineData("resized sidebar")]   // dragged wider (11-27), with hover expand
    [InlineData("customized sidebar")] // #199: hidden pages, a start page, reordered rows
    [InlineData("ctrl+b")]            // Ctrl+B with the sidebar hidden
    [InlineData("tray")]              // close to tray, shown again
    [InlineData("minimized")]         // minimized and restored
    [InlineData("mini player")]       // to the mini player and back
    public void HideSidebarUntilHover_HoldsForEveryStartUpShape(string shape)
    {
        var settings = new AppSettings { SidebarAutoHide = true };
        switch (shape)
        {
            case "maximized": settings.MainWindowState = "Maximized"; break;
            case "full screen": settings.OpenInFullScreen = true; settings.MainWindowState = "Maximized"; break;
            case "interface 150%": settings.UiScalePercent = 150; break;
            case "interface 60%": settings.UiScalePercent = 60; break;
            case "resized sidebar": settings.SidebarExpandedWidth = 300; settings.SidebarHoverExpand = true; break;
            case "customized sidebar":
                settings.SidebarHiddenPages = ["genres", "folders"];
                settings.StartPage = "albums";
                settings.SidebarPageOrder = ["artists", "albums", "songs", "home"];
                break;
        }
        // The settings load applies the interface size to every window (a process-wide factor).
        if (shape.StartsWith("interface")) Noctis.Helpers.UiScale.Install();
        try
        {
            StartUpShape(shape, settings);
        }
        finally
        {
            Noctis.Helpers.UiScale.SetFactor(1.0);
        }
    }

    private static void StartUpShape(string shape, AppSettings settings)
    {
        using var s = Start(() => settings);
        AssertTuckedAway(s, $"{shape}: at start-up");
        if (shape.StartsWith("interface"))
            Assert.Equal(settings.UiScalePercent / 100.0, Noctis.Helpers.UiScale.Factor);
        if (shape == "full screen") Assert.Equal(WindowState.FullScreen, s.Window.WindowState);

        var w = s.Window;
        void Call(string method) =>
            typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(w, null);
        switch (shape)
        {
            case "F11":
                // Control+Command+F on macOS (Shortcuts: a Mac keyboard's F11 is volume up).
                void FullScreenKey()
                {
                    if (OperatingSystem.IsMacOS()) w.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Meta | RawInputModifiers.Control);
                    else w.KeyPressQwerty(PhysicalKey.F11, RawInputModifiers.None);
                }
                FullScreenKey();
                ArtistAboutSheetTests.Pump();
                Assert.Equal(WindowState.FullScreen, w.WindowState);
                AssertTuckedAway(s, "F11: in full screen");
                FullScreenKey();
                ArtistAboutSheetTests.Pump();
                Assert.Equal(WindowState.Normal, w.WindowState);
                break;
            case "ctrl+b":
                w.KeyPressQwerty(PhysicalKey.B, RawInputModifiers.Control);
                ArtistAboutSheetTests.Pump();
                break;
            case "tray":
                w.Hide();
                ArtistAboutSheetTests.Pump();
                Call("ShowFromTray");
                break;
            case "minimized":
                w.WindowState = WindowState.Minimized;
                ArtistAboutSheetTests.Pump();
                Call("ShowFromTray");
                break;
            case "mini player":
                s.Vm.Settings.MiniPlayerEnabled = true;
                Call("ToggleMiniPlayer");
                ArtistAboutSheetTests.PumpFor(200);
                Assert.False(w.IsVisible, "the mini player did not open");
                Call("ToggleMiniPlayer");
                break;
        }
        Settle();
        AssertTuckedAway(s, $"{shape}: after");

        s.Move(0);
        Settle();
        Assert.True(s.Rail.IsVisible, $"{shape}: the left edge must bring the sidebar");
        Assert.Equal(0, s.Page.Margin.Left); // it slides over the page
        s.Move(800);
        Settle();
        AssertTuckedAway(s, $"{shape}: tucked away again");
    }
}
