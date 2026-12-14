using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using System;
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
        OverviewPanel.SizeChanged += (_, e) => ApplyOverviewWidth(e.NewSize.Width);
    }

    /// <summary>Overview columns by width. Container queries did this before, but their
    /// activators were attached to (and on every refresh torn down from) each control of each
    /// top-list row: twice the refresh's UI-thread time (Release, 50,000 plays, 11-30).</summary>
    internal void ApplyOverviewWidth(double width)
    {
        if (width <= 0) return;
        // Four summary tiles, two by two when narrow.
        HeroGrid.Columns = width <= 820 ? 2 : 4;
        // Top Artists | Albums | Songs: below this a list's titles get too short beside its
        // neighbours, so one list a row.
        TopListsGrid.Columns = width <= 1100 ? 1 : 3;
        // The Library card: its figures beside the formats, or above them when narrow (at 880
        // "1d 4h 31m" ran into "3:33").
        var stacked = width <= 1000;
        Grid.SetColumn(LibraryFacts, stacked ? 0 : 1);
        Grid.SetRow(LibraryFacts, stacked ? 1 : 0);
        Grid.SetColumnSpan(LibraryFacts, stacked ? 2 : 1);
        Grid.SetColumnSpan(LibraryBlock, stacked ? 2 : 1);
        LibraryBlock.Margin = stacked ? new Thickness(0, 0, 0, 16) : new Thickness(0, 0, 16, 0);
    }

    // The figures are formatted in the view model (durations in the UI language's units,
    // DurationText): a language switch while the page is up re-reads them.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Localization.Loc.Instance.CultureChanged += OnCultureChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Localization.Loc.Instance.CultureChanged -= OnCultureChanged;
        base.OnDetachedFromVisualTree(e);
    }

    // The language can be switched off the UI thread (a headless test's clean-up did, while a
    // Statistics page was still attached): the refresh touches the page, so it goes to its thread.
    private void OnCultureChanged(object? sender, EventArgs e)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) (DataContext as StatisticsViewModel)?.Refresh();
        else Avalonia.Threading.Dispatcher.UIThread.Post(() => (DataContext as StatisticsViewModel)?.Refresh());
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
