using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>Genres page (GitHub #220): a click or Enter on a row or a tile opens the genre; the
/// wall's tiles a line follow the page's width; a right-click on either opens the genre's menu
/// (<see cref="GenreContextMenuBuilder"/>, Discord 12-17).</summary>
public partial class GenresView : UserControl
{
    private GenreContextMenuBuilder? _menuBuilder;
    private string? _menuCulture;

    public GenresView()
    {
        InitializeComponent();
        GenreList.AddHandler(KeyDownEvent, OnGenreListKeyDown, RoutingStrategies.Tunnel);
        // ContextRequested bubbles: one handler a list covers every tile and row.
        GenreWall.ContextRequested += OnGenreContextRequested;
        GenreList.ContextRequested += OnGenreContextRequested;
    }

    /// <summary>The genre's menu, built once per language (internal for tests).</summary>
    internal ContextMenu? GenreMenu => _menuBuilder?.Menu;

    private void OnGenreContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        // The tile or row under the pointer: the first element up from it that holds a genre.
        Control? owner = null;
        for (var v = e.Source as Visual; v != null && !ReferenceEquals(v, sender); v = v.GetVisualParent())
            if (v is Control { DataContext: GenreRow } c) { owner = c; break; }
        if (owner?.DataContext is not GenreRow row || DataContext is not GenresViewModel vm) return;
        OpenGenreMenu(owner, row, vm);
        e.Handled = true;
    }

    internal void OpenGenreMenu(Control owner, GenreRow row, GenresViewModel vm)
    {
        var culture = Noctis.Localization.Loc.Instance.Culture.Name;
        if (_menuBuilder == null || _menuCulture != culture)
        {
            if (_menuBuilder?.Menu.IsOpen == true) _menuBuilder.Menu.Close();
            _menuCulture = culture;
            _menuBuilder = new GenreContextMenuBuilder();
            _menuBuilder.Build(this);
        }
        _menuBuilder.Bind(row, vm.PlayGenreCommand, vm.ShuffleGenreCommand, vm.RenameGenreCommand,
            vm.MergeGenreCommand, vm.UndoGenreRuleCommand, vm.RuleActions != null);
        var menu = _menuBuilder.Menu;
        ContextMenuCoordinator.NotifyOpening(menu);
        MenuOpenAnimation.CloseNow(menu);
        // Opened directly (never set as a control's ContextMenu), so a recycled tile or row
        // can't open a menu bound to the genre it showed before.
        menu.Placement = PlacementMode.Pointer;
        menu.Open(owner);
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
