using Avalonia.Headless.XUnit;
using Xunit;
using static Noctis.Tests.ListColumnsIssue151Tests;

namespace Noctis.Tests;

/// <summary>
/// Songs list header (12-18): the sort arrow is placed while the header is arranged, and it
/// clamped itself to the column's slot computed from the header's previous width (Bounds is
/// only updated after the arrange). A wider or narrower window moves every column right of the
/// flexing Title / Artist / Album, so the arrow of such a column stayed where the column used to
/// be, over another column, until something else re-arranged the header.
/// </summary>
public class SongsSortArrowResize1218Tests
{
    [AvaloniaTheory]
    [InlineData(1700)]
    [InlineData(1100)]
    public void WindowResized_SortArrowStaysInItsColumn(double newWidth)
    {
        var (vm, view, win) = MountSongs(20);
        try
        {
            vm.SortColumn = "Plays";
            vm.SortAscending = true;
            Settle(win);
            var header = Header(view);
            Assert.True(header.SortArrow.IsVisible);

            win.Width = newWidth;
            Settle(win);

            var layout = view.Columns;
            var i = layout.Visible.ToList().FindIndex(s => s.Key == "Plays");
            var (widths, offsets) = layout.Compute(header.Bounds.Width);
            var arrow = header.SortArrow.Bounds;
            Assert.True(arrow.Left >= offsets[i] && arrow.Right <= offsets[i] + widths[i],
                $"arrow {arrow} outside the Plays slot {offsets[i]}..{offsets[i] + widths[i]} (header {header.Bounds.Width})");
        }
        finally { win.Close(); }
    }
}
