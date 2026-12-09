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
/// that closes the pop-up. Cancel, Esc and Alt+F4 close it and drop what was typed.
/// </summary>
public partial class ChangePasswordDialog : Window
{
    private SettingsViewModel? _vm;

    public ChangePasswordDialog()
    {
        InitializeComponent();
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

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            Close();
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
