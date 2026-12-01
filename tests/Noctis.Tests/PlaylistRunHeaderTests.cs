using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 UI polish: a playlist of mixed songs showed "ALBUM · 1 TRACK" above every row (each song
/// its own album run). The album header now opens runs of two or more songs only; a single song's
/// album is in its row's Album column.
/// </summary>
public class PlaylistRunHeaderTests
{
    [AvaloniaFact]
    public async Task HeaderShows_ForRunsOfTwoOrMore_Only()
    {
        // Runs of 1, 3, 12, 2, 7, 1, 1, ...: the first song is alone, the next three share an album.
        var (win, _, list, _) = await PlaylistScrollLayoutCycleTests.Mount(PlaylistScrollLayoutCycleTests.AlbumRunTracks(20));
        try
        {
            bool HeaderShown(int index)
            {
                var row = list.ContainerFromIndex(index)!;
                return row.GetVisualDescendants().OfType<StackPanel>()
                    .First(p => p.Classes.Contains("album-run-header")).IsVisible;
            }
            Assert.False(HeaderShown(0)); // a run of one
            Assert.True(HeaderShown(1));  // a run of three starts
            Assert.False(HeaderShown(2)); // inside the run
            Assert.True(HeaderShown(4));  // a run of twelve starts
        }
        finally { win.Close(); }
    }
}
