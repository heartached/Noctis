using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Noctis.Views;

/// <summary>
/// GitHub #74: asks for a badge name. <see cref="Result"/> is null on cancel. Owner 12-12: in
/// the rounded pill pop-up (PillDialogHost turns every Close() into the shared animated close,
/// played once), with the header's round check and X.
/// </summary>
public partial class BadgeNameDialog : Window
{
    public string? Result { get; private set; }

    public BadgeNameDialog()
    {
        InitializeComponent();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // The card's open animation is PillDialogHost's; just put the caret in the name.
        Dispatcher.UIThread.Post(() => NameTextBox.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>The check is grey until there is a name to add.</summary>
    private void OnNameChanged(object? sender, TextChangedEventArgs e) =>
        AddButton.IsEnabled = !string.IsNullOrWhiteSpace(NameTextBox.Text);

    private void OnAddClick(object? sender, RoutedEventArgs e) => Accept();

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; Accept(); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Esc closes from anywhere in the card, as the X does.
        if (e.Key == Key.Escape) { e.Handled = true; Close(); return; }
        base.OnKeyDown(e);
    }

    private void Accept()
    {
        var name = NameTextBox.Text?.Trim();
        if (string.IsNullOrEmpty(name)) { NameTextBox.Focus(); return; }
        Result = name;
        Close();
    }
}
