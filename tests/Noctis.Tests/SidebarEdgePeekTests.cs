using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #171: with the lyrics page up in fullscreen the sidebar is hidden
/// (MainWindow.UpdateImmersiveLyricsState), and the mouse at the left edge never brought it
/// back. The real strip and rail from MainWindow.axaml, driven by the headless mouse.
/// </summary>
public class SidebarEdgePeekTests
{
    private sealed class Rig
    {
        public required Window Host;
        public required Border Edge;
        public required Border Rail;
        public required SidebarEdgePeek Peek;
        public bool Hidden = true;
        public bool HoverExpand = true;
        public bool Pinned;
        public bool Expanded;

        public void Move(double x, double y = 300)
        {
            Host.MouseMove(new Point(x, y));
            for (var i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();
        }
    }

    private static Rig Build(bool hoverExpand = true, bool pinned = false)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var main = new MainWindow();
        var edge = main.FindControl<Border>("SidebarRevealEdge");
        Assert.NotNull(edge); // the left-edge strip that brings the hidden rail back
        var rail = main.FindControl<Border>("SidebarWrapper")!;
        ((Panel)edge.Parent!).Children.Remove(edge);
        ((Panel)rail.Parent!).Children.Remove(rail);
        rail.Transitions = null;
        // What the shell does when the sidebar hides (MainWindow's IsSidebarHidden handler).
        rail.Width = 0;
        rail.IsVisible = false;

        var page = new Border { Background = Avalonia.Media.Brushes.Black }; // the lyrics page
        var host = new Window { Width = 1200, Height = 700, Content = new Panel { Children = { page, edge, rail } } };
        Rig? rig = null;
        var peek = new SidebarEdgePeek(edge, rail, () => rig!.Hidden, () => rig!.HoverExpand,
            () => rig!.Pinned, e => rig!.Expanded = e);
        rig = new Rig { Host = host, Edge = edge, Rail = rail, Peek = peek, HoverExpand = hoverExpand, Pinned = pinned };
        peek.SyncHidden();
        host.Show();
        rig.Move(600);
        return rig;
    }

    [AvaloniaFact]
    public void HiddenSidebar_SlidesIn_AtTheLeftEdge_AndAwayAgain()
    {
        var r = Build(hoverExpand: false);
        Assert.False(r.Rail.IsVisible);

        r.Move(0); // the very first column of pixels, as a fullscreen window gives it
        Assert.True(r.Peek.IsPeeking, "the mouse at the left edge must reveal the sidebar");
        Assert.True(r.Rail.IsVisible);
        Assert.Equal(SidebarEdgePeek.RailWidth, r.Rail.Width);

        r.Move(30); // onto the rail itself: it stays
        Assert.True(r.Rail.IsVisible);
        Assert.Equal(SidebarEdgePeek.RailWidth, r.Rail.Width); // hover expand off: icons only
        Assert.False(r.Expanded);

        r.Move(600); // back onto the lyrics: tucked away again
        Assert.False(r.Peek.IsPeeking);
        Assert.False(r.Rail.IsVisible);
        Assert.Equal(0, r.Rail.Width);
        r.Host.Close();
    }

    [AvaloniaFact]
    public void Peek_ExpandsOnHover_WhenHoverExpandIsOn()
    {
        var r = Build(hoverExpand: true);
        r.Move(2);
        r.Move(30);
        Assert.Equal(SidebarEdgePeek.ExpandedWidth, r.Rail.Width);
        Assert.True(r.Expanded);
        r.Move(900);
        Assert.False(r.Rail.IsVisible);
        Assert.False(r.Expanded);
        r.Host.Close();
    }

    /// <summary>11-23 feedback: with "Hide sidebar until hover" and "Hover to expand" both on,
    /// touching the edge brought the icon rail, and only a second hover on the rail expanded
    /// it. One touch of the edge now brings the expanded sidebar, and it stays expanded while
    /// the pointer moves onto it.</summary>
    [AvaloniaFact]
    public void Peek_TouchingTheEdge_BringsTheExpandedSidebarAtOnce()
    {
        var r = Build(hoverExpand: true);
        r.Move(2);
        Assert.True(r.Rail.IsVisible);
        Assert.Equal(SidebarEdgePeek.ExpandedWidth, r.Rail.Width);
        Assert.True(r.Expanded);
        r.Move(120); // onto the expanded rail
        Assert.Equal(SidebarEdgePeek.ExpandedWidth, r.Rail.Width);
        Assert.True(r.Expanded);
        r.Move(900);
        Assert.False(r.Rail.IsVisible);
        Assert.False(r.Expanded);
        r.Host.Close();
    }

    [AvaloniaFact]
    public void Peek_IsPinnedWide_WhenKeepExpandedIsOn()
    {
        var r = Build(hoverExpand: false, pinned: true);
        r.Move(1);
        Assert.Equal(SidebarEdgePeek.ExpandedWidth, r.Rail.Width);
        r.Host.Close();
    }

    [AvaloniaFact]
    public void Edge_OnlyExists_WhileTheSidebarIsHidden()
    {
        var r = Build();
        Assert.True(r.Edge.IsVisible);
        r.Hidden = false;
        r.Peek.SyncHidden();
        Assert.False(r.Edge.IsVisible);
        // Not hidden: the edge does nothing (the normal hover handler owns the rail).
        r.Move(0);
        Assert.False(r.Peek.IsPeeking);
        r.Host.Close();
    }

    /// <summary>GitHub #233 (Hide sidebar until hover): keyboard focus inside the slid-in rail
    /// keeps it there with the pointer gone, and focus leaving tucks it away.</summary>
    [AvaloniaFact]
    public void KeyboardFocusInsideTheRail_KeepsItOpen()
    {
        var r = Build(hoverExpand: false);
        // A focusable stand-in for the rail's rows (unbound here, so the real rows are empty),
        // filling the rail like its real content so the pointer lands on it. Put in before the
        // rail slides in: swapped in under the resting pointer (as this test did), the old
        // content took the rail's IsPointerOver with it until Avalonia's next hit test, which
        // waits for a render tick on the wall clock, and with no CloseDelay here the rail
        // sometimes tucked away first. The shell's 300 ms CloseDelay rides that out.
        var target = new Button
        {
            Content = "Row",
            Focusable = true,
            Background = Avalonia.Media.Brushes.Transparent,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
        };
        r.Rail.Child = target;
        r.Move(0);
        r.Move(30);
        Assert.True(r.Peek.IsPeeking);
        // Tab into it (GitHub #290: a click's focus does not count, see below).
        Assert.True(target.Focus(Avalonia.Input.NavigationMethod.Tab),
            $"focus refused: peeking {r.Peek.IsPeeking}, rail visible {r.Rail.IsVisible}, rail bounds {r.Rail.Bounds}, row visible {target.IsEffectivelyVisible}");
        Dispatcher.UIThread.RunJobs();

        r.Move(700); // pointer back on the page, focus still in the rail
        Assert.True(r.Peek.IsPeeking, "focus inside the sidebar must keep it open");
        Assert.True(r.Rail.IsVisible);

        // Focus moves onto the page (a control far from the rail).
        var onPage = new Button { Content = "Page", Focusable = true, Margin = new Thickness(800, 0, 0, 0) };
        ((Panel)r.Host.Content!).Children.Add(onPage);
        Dispatcher.UIThread.RunJobs();
        Assert.True(onPage.Focus());
        for (var i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();
        Assert.False(r.Peek.IsPeeking);
        Assert.False(r.Rail.IsVisible);
        r.Host.Close();
    }

    /// <summary>GitHub #290: a click on a row focuses the row, and that focus stays after the
    /// click. It kept the rail open for good once the pointer left. Only focus that is in use
    /// (keyboard navigation, a text box) holds it.</summary>
    [AvaloniaTheory]
    [InlineData("click")]
    [InlineData("textbox")]
    public void OnlyFocusInUse_KeepsTheRailOpen(string kind)
    {
        var r = Build(hoverExpand: false);
        Control target = kind == "textbox"
            ? new TextBox { Text = "Rename me" }
            : new Button { Content = "Row", Focusable = true, Background = Avalonia.Media.Brushes.Transparent };
        target.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        target.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        r.Rail.Child = target;
        r.Move(0);
        r.Move(30);
        Assert.True(r.Peek.IsPeeking);
        Assert.True(target.Focus(kind == "textbox" ? Avalonia.Input.NavigationMethod.Unspecified : Avalonia.Input.NavigationMethod.Pointer));
        Dispatcher.UIThread.RunJobs();

        r.Move(700);
        if (kind == "textbox")
        {
            Assert.True(r.Peek.IsPeeking, "typing in the sidebar must keep it open");
            Assert.True(r.Rail.IsVisible);
        }
        else
        {
            Assert.False(r.Peek.IsPeeking, "a clicked row's focus must not keep the sidebar open");
            Assert.False(r.Rail.IsVisible);
        }
        r.Host.Close();
    }

    /// <summary>With a CloseDelay the rail waits out the grace period before tucking away,
    /// and coming back within it keeps the rail.</summary>
    [AvaloniaFact]
    public async Task CloseDelay_KeepsTheRail_ForTheGracePeriod()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var r = Build(hoverExpand: false);
        // Rebuild the peek with a delay over the same strip and rail.
        var hidden = true;
        var peek = new SidebarEdgePeek(r.Edge, r.Rail, () => hidden, () => false, () => false, _ => { })
        {
            CloseDelay = TimeSpan.FromMilliseconds(150),
        };
        r.Hidden = false; // silence the first peek
        peek.SyncHidden();

        r.Move(0);
        Assert.True(peek.IsPeeking);
        r.Move(700);
        Assert.True(peek.IsPeeking, "still inside the grace period");
        r.Move(30); // back onto the rail in time
        await Task.Delay(250);
        Dispatcher.UIThread.RunJobs();
        Assert.True(peek.IsPeeking);

        r.Move(700);
        await Task.Delay(250);
        for (var i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();
        Assert.False(peek.IsPeeking);
        Assert.False(r.Rail.IsVisible);
        r.Host.Close();
    }
}
