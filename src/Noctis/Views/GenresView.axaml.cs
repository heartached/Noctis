using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>Genres page (GitHub #220): a click or Enter on a row or a tile opens the genre; the
/// wall's tiles a line follow the page's width.</summary>
public partial class GenresView : UserControl
{
    public GenresView()
    {
        InitializeComponent();
        GenreList.AddHandler(KeyDownEvent, OnGenreListKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>The wall's margins (9 + 2) and the vertical scrollbar's gutter.</summary>
    internal const double WallChromeWidth = 27;

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateGridColumns(e.NewSize.Width);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        UpdateGridColumns(Bounds.Width);
    }

    private void UpdateGridColumns(double viewWidth)
    {
        // Each tile carries its 7 px margin on both sides: the line is the tiles' widths plus those.
        if (viewWidth > 0 && DataContext is GenresViewModel vm)
            vm.UpdateGridColumns(viewWidth - WallChromeWidth);
    }

    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        // The row's Play / Shuffle buttons run their own commands.
        for (var v = e.Source as Visual; v != null && !ReferenceEquals(v, sender); v = v.GetVisualParent())
            if (v is Button) return;
        if (sender is Control { DataContext: GenreRow row } && DataContext is GenresViewModel vm)
            vm.OpenGenreCommand.Execute(row);
    }

    private void OnGenreListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || GenreList.SelectedItem is not GenreRow row || DataContext is not GenresViewModel vm) return;
        vm.OpenGenreCommand.Execute(row);
        e.Handled = true;
    }
}
