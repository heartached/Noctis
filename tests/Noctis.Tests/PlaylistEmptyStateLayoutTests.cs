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
/// 12-17e (design D): the rail is two strips after the list (Featured Artists, Suggested); the
/// same rules hold for them.
/// </summary>
public class PlaylistEmptyStateLayoutTests
{
    private static Border ColumnHeaders(Noctis.Views.PlaylistView view) => view.FindControl<Border>("ColumnHeaderBar")!;

    [AvaloniaFact]
    public async Task EmptyPlaylist_HidesColumnHeaders_AndTheEmptyStrips()
    {
        var (win, view, _, _) = await PlaylistScrollLayoutCycleTests.Mount(new());
        try
        {
            var vm = (PlaylistViewModel)view.DataContext!;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.ShowEmptyManual);
            Assert.False(ColumnHeaders(view).IsVisible);
            Assert.False(view.FindControl<StackPanel>("Strips")!.IsVisible);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task PlaylistWithSongs_ShowsColumnHeaders_AndTheStrips_UnlessSwitchedOff()
    {
        var (win, view, _, _) = await PlaylistScrollLayoutCycleTests.Mount(PlaylistScrollLayoutCycleTests.AlbumRunTracks(10));
        try
        {
            var vm = (PlaylistViewModel)view.DataContext!;
            Assert.True(ColumnHeaders(view).IsVisible);
            Assert.True(view.FindControl<StackPanel>("Strips")!.IsVisible); // featured artists
            vm.ShowSideRail = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.FindControl<StackPanel>("Strips")!.IsVisible);
        }
        finally { win.Close(); }
    }

    /// <summary>The strips stay at any width (they are under the list, not beside it); a narrow page
    /// (the mockup's 1240, Interface Size 200 % halves the page) folds the Added column instead.</summary>
    [AvaloniaFact]
    public async Task NarrowPage_KeepsTheStrips_AndFoldsAdded()
    {
        var (win, view, list, _) = await PlaylistScrollLayoutCycleTests.Mount(PlaylistScrollLayoutCycleTests.AlbumRunTracks(10));
        try
        {
            var strips = view.FindControl<StackPanel>("Strips")!;
            Assert.True(strips.IsVisible); // 1600 px wide
            Assert.False(list.Classes.Contains("narrow"));
            win.Width = 900;
            win.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.True(strips.IsVisible);
            Assert.True(list.Classes.Contains("narrow"));
            var added = view.FindControl<Grid>("ColumnHeaderRow")!.Children.OfType<TextBlock>().First(t => t.Classes.Contains("added-cell"));
            Assert.Equal(0, added.Bounds.Width);
            win.Width = 1400;
            win.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.False(list.Classes.Contains("narrow"));
        }
        finally { win.Close(); }
    }
}
