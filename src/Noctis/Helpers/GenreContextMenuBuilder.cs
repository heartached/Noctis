using System.Windows.Input;
using Avalonia.Controls;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Helpers;

/// <summary>
/// The right-click menu on a genre, on the Genres page's wall and list (Discord, Halil 12-17), in
/// the v2 look (<see cref="MenuV2"/>): Play, Shuffle · Rename…, Merge Into… · Undo, the last only
/// when the genre shown comes from a rename or merge. Rename and Merge Into are left out for
/// Unknown (the untagged songs). Built once per view and language, bound per genre.
/// </summary>
public sealed class GenreContextMenuBuilder
{
    public MenuItem Play { get; private set; } = null!;
    public MenuItem Shuffle { get; private set; } = null!;
    public MenuItem Rename { get; private set; } = null!;
    public MenuItem MergeInto { get; private set; } = null!;
    public MenuItem Undo { get; private set; } = null!;

    public ContextMenu Menu { get; private set; } = null!;

    /// <param name="resourceHost">Control the line icons resolve from; the application otherwise.</param>
    public ContextMenu Build(Control? resourceHost = null)
    {
        var host = resourceHost ?? new Border();
        Menu = new ContextMenu();
        Menu.Classes.Add(MenuV2.MenuClass);
        var items = Menu.Items;

        Play = MenuV2.Row(host, Loc.T("LibraryAlbums.Play"), "MenuLinePlay");
        Shuffle = MenuV2.Row(host, Loc.T("LibraryAlbums.Shuffle"), "MenuLineShuffle");
        items.Add(Play);
        items.Add(Shuffle);

        items.Add(new Separator());
        Rename = MenuV2.Row(host, Loc.T("Genres.Rename"), "MenuLineEdit");
        MergeInto = MenuV2.Row(host, Loc.T("Genres.MergeInto"), "MenuLineGroupAlbums");
        items.Add(Rename);
        items.Add(MergeInto);

        items.Add(new Separator());
        Undo = MenuV2.Row(host, string.Empty, "MenuLineUngroup");
        items.Add(Undo);
        return Menu;
    }

    public void Bind(GenreRow row, ICommand play, ICommand shuffle, ICommand rename, ICommand merge, ICommand undo, bool rulesAvailable)
    {
        Menu.DataContext = row;
        Set(Play, play, row);
        Set(Shuffle, shuffle, row);
        Set(Rename, rename, row);
        Set(MergeInto, merge, row);
        Set(Undo, undo, row);

        var editable = rulesAvailable && GenreRuleActions.CanEdit(row.Name);
        Rename.IsVisible = editable;
        MergeInto.IsVisible = editable;
        Undo.IsVisible = editable && GenreRuleActions.CanUndo(row.Name);
        Undo.Header = Undo.IsVisible ? GenreRuleActions.UndoText(row.Name) : string.Empty;
        MenuV2.RefreshLayout(Menu.Items);
    }

    private static void Set(MenuItem item, ICommand command, GenreRow row)
    {
        item.Command = command;
        item.CommandParameter = row;
    }
}
