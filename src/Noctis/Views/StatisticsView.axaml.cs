using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class StatisticsView : UserControl
{
    public StatisticsView()
    {
        InitializeComponent();
        // The top lists' rows live in StatsTopList (shared with the Settings tab, where rows
        // stay read-only); their taps bubble up to here.
        AddHandler(InputElement.TappedEvent, OnStatsItemTapped, RoutingStrategies.Bubble);
    }

    /// <summary>GitHub #222: a Last.fm row the library has opens its artist or album page; every
    /// other row stays read-only (the commands ignore rows that aren't linked).</summary>
    private void OnStatsItemTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not StatisticsViewModel vm || e.Source is not Visual source) return;
        var row = source.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(x => x.Classes.Contains("stats-item"));
        switch (row?.DataContext)
        {
            case StatsArtistTile { IsLinked: true } tile:
                vm.OpenArtistCommand.Execute(tile);
                e.Handled = true;
                break;
            case StatsRankRow { IsLinked: true } rankRow:
                vm.OpenRankRowCommand.Execute(rankRow);
                e.Handled = true;
                break;
        }
    }
}
