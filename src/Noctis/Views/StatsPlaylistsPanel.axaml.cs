using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>Statistics › Top Playlists: the list and the chosen playlist's hours.</summary>
public partial class StatsPlaylistsPanel : UserControl
{
    /// <summary>Below this width the chart goes under the list.</summary>
    internal const double StackBelow = 900;

    public StatsPlaylistsPanel()
    {
        InitializeComponent();
        // A row's tap picks its playlist; handled here so the page's own row handler (Last.fm
        // rows) never sees it.
        PlaylistList.AddHandler(TappedEvent, OnRowTapped, RoutingStrategies.Bubble);
        Layout.SizeChanged += (_, e) => ApplyWidth(e.NewSize.Width);
    }

    internal void ApplyWidth(double width)
    {
        if (width <= 0) return;
        var stacked = width < StackBelow;
        Grid.SetColumn(HoursColumn, stacked ? 0 : 1);
        Grid.SetRow(HoursColumn, stacked ? 1 : 0);
        Grid.SetColumnSpan(HoursColumn, stacked ? 2 : 1);
        Grid.SetColumnSpan(ListColumn, stacked ? 2 : 1);
        ListColumn.Margin = stacked ? new Thickness(0, 0, 0, 18) : new Thickness(0, 0, 16, 0);
    }

    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not StatisticsViewModel vm || e.Source is not Visual source) return;
        var row = source.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(x => x.Classes.Contains("stats-item"));
        if (row?.DataContext is not StatsRankRow rankRow) return;
        vm.SelectPlaylistCommand.Execute(rankRow);
        e.Handled = true;
    }
}
