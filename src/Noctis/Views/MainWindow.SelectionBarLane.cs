using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Noctis.Views;

/// <summary>
/// The song lists' selection bar (TrackSelectionBar) lives in its page, beside the sidebar and
/// any docked panel, but rests on the player island's lane (owner 12-17): the island's own
/// centre line, a fixed gap over its top, on every page.
/// </summary>
public partial class MainWindow : ISelectionBarLaneHost
{
    /// <summary>Space between the bar's bottom edge and the island's top.</summary>
    internal const double SelectionBarGap = 18;

    /// <summary>The island's height (PlaybackBarView, IslandBorder), held for while it is not
    /// mounted (nothing loaded), so the bar does not drop when a song starts.</summary>
    internal const double IslandSlotHeight = 50;

    private Control? _laneIsland;
    private Control? _laneIdleIsland;

    Point? ISelectionBarLaneHost.SelectionBarLane() => SelectionBarLane();

    /// <summary>The middle of the bar's bottom edge, in window coordinates.</summary>
    internal Point? SelectionBarLane()
    {
        _laneIsland ??= this.FindControl<Control>("PlaybackIsland");
        _laneIdleIsland ??= this.FindControl<Control>("IdleIsland");
        if (_laneIsland?.GetVisualParent() is not Visual parent || parent.Bounds.Width <= 0) return null;
        // The island's slot: centred in its parent between its margins (a docked lyrics panel's
        // room is on its right, MainWindow.LyricsPanel), mounted or not.
        var margin = _laneIsland.Margin;
        var centreX = (parent.Bounds.Width + margin.Left - margin.Right) / 2;
        var top = parent.Bounds.Height - margin.Bottom - IslandSlotHeight;
        // A pill standing taller than the slot lifts the lane, so the bar never covers it.
        foreach (var pill in new[] { _laneIsland, _laneIdleIsland })
            if (pill is { IsVisible: true } && pill.Opacity > 0 && pill.Bounds.Height > 0 && ReferenceEquals(pill.GetVisualParent(), parent))
                top = Math.Min(top, pill.Bounds.Top);
        return parent.TranslatePoint(new Point(centreX, top - SelectionBarGap), this);
    }
}
