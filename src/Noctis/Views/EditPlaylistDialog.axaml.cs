using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Edit Playlist in the rounded pill pop-up (PillDialogHost: the blurred app behind and the
/// shared open/close animation). Every close — X, Save, Esc, Alt+F4 — is a plain Close()
/// the host turns into the animated one, played once.
/// </summary>
public partial class EditPlaylistDialog : Window
{
    public EditPlaylistDialog()
    {
        InitializeComponent();
        DiscardQuestion.FocusOnKeep = NameTextBox;
        DiscardQuestion.Discarded += (_, _) => (DataContext as EditPlaylistDialogViewModel)?.CancelCommand.Execute(null);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => RequestClose();

    /// <summary>The X and Esc (owner 12-11): unchanged closes at once; a change asks "Discard
    /// changes?" first.</summary>
    private void RequestClose()
    {
        if (DataContext is not EditPlaylistDialogViewModel vm) return;
        if (vm.HasChanges) DiscardQuestion.Show();
        else vm.CancelCommand.Execute(null);
    }

    /// <summary>The "Discard changes?" question is up (or opening).</summary>
    internal bool IsDiscardQuestionOpen => DiscardQuestion.IsOpen;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // The card's open animation is PillDialogHost's; just put the caret in the name.
        Dispatcher.UIThread.Post(() => NameTextBox.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Closes the dialog. PillDialogHost turns the close into the animated one (it plays once
    /// however many closes arrive). The caller reads the edit from the view model's
    /// PlaylistSaved event, so nothing rides on Close(result).
    /// </summary>
    public Task CloseAnimatedAsync()
    {
        Close();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Esc is the X (asks first when something changed); on the "Discard changes?" question it
    /// means Keep Editing. An open folder suggestion list takes the first Esc itself (the
    /// AutoCompleteBox handles it), so that one only closes the list.
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is EditPlaylistDialogViewModel)
        {
            e.Handled = true;
            if (IsDiscardQuestionOpen) DiscardQuestion.KeepEditing();
            else RequestClose();
            return;
        }
        base.OnKeyDown(e);
    }

    /// <summary>The chevron in the folder pill: every existing folder (filtered by whatever is
    /// typed), since the box on its own only suggests while typing.</summary>
    private void OnShowFoldersClick(object? sender, RoutedEventArgs e)
    {
        var open = !FolderBox.IsDropDownOpen;
        FolderBox.Focus();
        FolderBox.IsDropDownOpen = open;
    }
}
