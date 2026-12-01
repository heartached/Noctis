using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 UI polish: an empty playlist showed the column headers (# Title Album Added Favorite
/// Time) over its "This playlist is empty" message and a bare right rail with nothing in it.
/// </summary>
public class PlaylistEmptyStateLayoutTests
{
    private static Grid ColumnHeaders(Noctis.Views.PlaylistView view)
        => view.FindControl<Grid>("TrackListWrapper")!.Parent is Grid column
            ? column.Children.OfType<Grid>().First(g => Grid.GetRow(g) == 0)
            : throw new InvalidOperationException("layout changed");

    [AvaloniaFact]
    public async Task EmptyPlaylist_HidesColumnHeaders_AndTheEmptyRail()
    {
        var (win, view, _, _) = await PlaylistScrollLayoutCycleTests.Mount(new());
        try
        {
            var vm = (PlaylistViewModel)view.DataContext!;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.ShowEmptyManual);
            Assert.False(ColumnHeaders(view).IsVisible);
            Assert.False(view.FindControl<Border>("PlaylistSideRail")!.IsVisible);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task PlaylistWithSongs_ShowsColumnHeaders_AndTheRail_UnlessSwitchedOff()
    {
        var (win, view, _, _) = await PlaylistScrollLayoutCycleTests.Mount(PlaylistScrollLayoutCycleTests.AlbumRunTracks(10));
        try
        {
            var vm = (PlaylistViewModel)view.DataContext!;
            Assert.True(ColumnHeaders(view).IsVisible);
            Assert.True(view.FindControl<Border>("PlaylistSideRail")!.IsVisible); // featured artists
            vm.ShowSideRail = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.FindControl<Border>("PlaylistSideRail")!.IsVisible);
        }
        finally { win.Close(); }
    }

    /// <summary>A narrow page (Interface Size 200 % halves it) folds the rail; a wide one keeps it.</summary>
    [AvaloniaFact]
    public async Task NarrowPage_FoldsTheRail()
    {
        var (win, view, _, _) = await PlaylistScrollLayoutCycleTests.Mount(PlaylistScrollLayoutCycleTests.AlbumRunTracks(10));
        try
        {
            var host = view.FindControl<Panel>("RailHost")!;
            Assert.True(host.IsVisible); // 1600 px wide
            win.Width = 900;
            win.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.False(host.IsVisible);
            win.Width = 1400;
            win.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.True(host.IsVisible);
        }
        finally { win.Close(); }
    }
}
