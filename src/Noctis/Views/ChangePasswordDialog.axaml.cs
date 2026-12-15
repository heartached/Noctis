using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Settings → Account: Change password in the pill pop-up with the blurred app behind (owner
/// 12-09; it was a row that folded open in the account card). The box and the eye bind the view
/// model's <see cref="SettingsViewModel.ChangePasswordValue"/> and
/// <see cref="SettingsViewModel.IsPasswordRevealed"/>; Save and Enter run
/// <see cref="SettingsViewModel.ChangePrimaryPasswordCommand"/>, which turns
/// <see cref="SettingsViewModel.IsChangePasswordVisible"/> off when the password is saved, and
/// that closes the pop-up. The X and Esc close it (asking first once something is typed), as
/// does Alt+F4; closing drops what was typed.
/// </summary>
public partial class ChangePasswordDialog : Window
{
    private SettingsViewModel? _vm;

    public ChangePasswordDialog()
    {
        InitializeComponent();
        DiscardQuestion.FocusOnKeep = PasswordBox;
        DiscardQuestion.Discarded += (_, _) => Close();
    }

    public ChangePasswordDialog(SettingsViewModel vm) : this()
    {
        DataContext = vm;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm = DataContext as SettingsViewModel;
        if (_vm != null) _vm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Saved (or the account went away under it): nothing left to change here.
        if (e.PropertyName == nameof(SettingsViewModel.IsChangePasswordVisible) && _vm?.IsChangePasswordVisible == false)
            Close();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Dispatcher.UIThread.Post(() => PasswordBox.Focus(), DispatcherPriority.Loaded);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_vm != null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            // Closed without saving: drop the typed password and hide the eye's reveal again.
            if (_vm.IsChangePasswordVisible) _vm.ToggleChangePasswordCommand.Execute(null);
        }
        base.OnClosed(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => RequestClose();

    /// <summary>The X and Esc (owner 12-11): nothing typed closes at once; a typed password asks
    /// "Discard changes?" first (closing drops it, OnClosed).</summary>
    private void RequestClose()
    {
        if (!string.IsNullOrEmpty(_vm?.ChangePasswordValue)) DiscardQuestion.Show();
        else Close();
    }

    /// <summary>The "Discard changes?" question is up (or opening).</summary>
    internal bool IsDiscardQuestionOpen => DiscardQuestion.IsOpen;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Esc is the X; on the "Discard changes?" question it means Keep Editing.
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            if (IsDiscardQuestionOpen) DiscardQuestion.KeepEditing();
            else RequestClose();
            return;
        }
        base.OnKeyDown(e);
    }

    /// <summary>Shows the pop-up over the main window; done at once without one (tests, no desktop).</summary>
    public static async Task ShowAsync(SettingsViewModel vm)
    {
        if (Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
            || desktop.MainWindow is not Window owner)
            return;
        var dialog = new ChangePasswordDialog(vm);
        DialogHelper.SizeToOwner(dialog, owner);
        await dialog.ShowDialog(owner);
    }
}
