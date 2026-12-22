using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>Rename… / Merge Into… on a genre (see <see cref="GenreRuleDialogViewModel"/>).</summary>
public partial class GenreRuleDialog : Window
{
    private GenreRuleDialogViewModel? _vm;

    public GenreRuleDialog()
    {
        InitializeComponent();
    }

    public GenreRuleDialog(GenreRuleDialogViewModel vm) : this()
    {
        DataContext = vm;
    }

    /// <summary>Over the main window; returns once closed (<see cref="GenreRuleActions.ShowDialog"/>).</summary>
    public static async Task ShowAsync(GenreRuleDialogViewModel vm)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner })
            return;
        var dialog = new GenreRuleDialog(vm);
        DialogHelper.SizeToOwner(dialog, owner);
        await dialog.ShowDialog(owner);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.CloseRequested -= OnCloseRequested;
        _vm = DataContext as GenreRuleDialogViewModel;
        if (_vm != null) _vm.CloseRequested += OnCloseRequested;
    }

    // PillDialogHost turns the close into the animated one.
    private void OnCloseRequested(object? sender, EventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        if (_vm != null) _vm.CloseRequested -= OnCloseRequested;
        base.OnClosed(e);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible || _vm == null) return;
            if (_vm.IsRename)
            {
                NameBox.Focus();
                NameBox.SelectAll();
            }
            else SearchBox.Focus();
        }, DispatcherPriority.Loaded);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _vm != null)
        {
            e.Handled = true;
            _vm.CancelCommand.Execute(null);
            return;
        }
        base.OnKeyDown(e);
    }
}
