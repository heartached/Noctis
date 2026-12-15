using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class ThemeEditorDialog : Window
{
    public CustomThemeDefinition? Result { get; private set; }

    public ThemeEditorDialog()
    {
        InitializeComponent();
    }

    public ThemeEditorDialog(ThemeEditorViewModel vm) : this()
    {
        DataContext = vm;
        // PillDialogHost turns Close() into the animated close (once, however many arrive).
        vm.Saved += def => { Result = def; Close(); };
        vm.Cancelled += () => { Result = null; Close(); };
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // The card's open animation is PillDialogHost's; just put the caret in the name.
        Dispatcher.UIThread.Post(() => NameTextBox.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>A colour row opens its picker from anywhere on the row. A click on the swatch
    /// itself has already toggled it (the swatch is the picker's own button).</summary>
    private void OnColorRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button row) return;
        var picker = row.FindDescendantOfType<ColorPickerFlyout>();
        if (picker is null) return;
        if (e.Source is Avalonia.Visual source && !ReferenceEquals(source, row) && picker.IsVisualAncestorOf(source)) return;
        picker.Open();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Escape closes the same way the X does.
        if (e.Key == Key.Escape && DataContext is ThemeEditorViewModel vm)
        {
            e.Handled = true;
            vm.CancelCommand.Execute(null);
            return;
        }
        base.OnKeyDown(e);
    }
}
