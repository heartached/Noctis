using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class ThemeEditorDialog : Window
{
    public CustomThemeDefinition? Result { get; private set; }

    /// <summary>Kept free round the card (the host's gutter, as the other pop-ups).</summary>
    private const double CardInset = 48;
    /// <summary>The header, the footer and a little of the middle always show.</summary>
    internal const double MinCardWidth = 600, MinCardHeight = 300;
    /// <summary>The least height the preview gives way to before the middle scrolls.</summary>
    internal const double PreviewMinHeight = 150;
    /// <summary>Under this, the tile row is too narrow for a name beside the hex field.</summary>
    internal const double NarrowTilesWidth = 800;

    public ThemeEditorDialog()
    {
        InitializeComponent();
        BodyScroll.SizeChanged += (_, _) => FitBody();
        ColorsPanel.SizeChanged += (_, _) => FitBody();
        // Narrow tiles put the hex field under the name (Grid.narrow styles).
        ColorTiles.SizeChanged += (_, e) => ColorTiles.Classes.Set("narrow", e.NewSize.Width < NarrowTilesWidth);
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

    // ── Room: the card never runs off a small window; its middle scrolls instead ──

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClientSizeProperty || change.Property == UiScale.AppliedProperty) FitCard();
    }

    private void FitCard()
    {
        // ClientSize already changes inside InitializeComponent, before the field is set.
        if (EditorCard is not { } card) return;
        var room = UiScale.ContentSize(this);
        card.MaxWidth = room.Width - CardInset > 0 ? Math.Max(room.Width - CardInset, MinCardWidth) : double.PositiveInfinity;
        card.MaxHeight = room.Height - CardInset > 0 ? Math.Max(room.Height - CardInset, MinCardHeight) : double.PositiveInfinity;
    }

    /// <summary>The middle fills the room it has (the preview takes what the colours leave),
    /// but never less than the preview's least height plus the colours: below that it scrolls.</summary>
    private void FitBody()
    {
        if (BodyScroll is not { } scroll || BodyGrid is not { } body || ColorsPanel is not { } colors) return;
        var least = PreviewMinHeight + PreviewCard.Margin.Top + colors.DesiredSize.Height;
        var height = Math.Max(scroll.Bounds.Height, least);
        if (Math.Abs(body.Height - height) > 0.5 || double.IsNaN(body.Height)) body.Height = height;
    }

    // ── Colour tiles ──

    /// <summary>A colour tile opens its picker from anywhere on it but its hex field. A click
    /// on the bar itself has already toggled it (the bar is the picker's own button).</summary>
    private void OnColorTileTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Border tile) return;
        var picker = tile.FindDescendantOfType<ColorPickerFlyout>();
        if (picker is null) return;
        if (e.Source is Visual source && (picker.IsVisualAncestorOf(source)
            || source.FindAncestorOfType<TextBox>(includeSelf: true) is not null)) return;
        picker.Open();
    }

    /// <summary>Leaving a hex field shows its colour again (invalid text snaps back).</summary>
    private void OnHexBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { Tag: string field } && DataContext is ThemeEditorViewModel vm) vm.CommitHexText(field);
    }

    /// <summary>Enter in a hex field applies it (it does not save the theme).</summary>
    private void OnHexBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (sender is TextBox { Tag: string field } && DataContext is ThemeEditorViewModel vm) vm.CommitHexText(field);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (DataContext is ThemeEditorViewModel vm)
        {
            // Escape closes the same way the X does.
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                vm.CancelCommand.Execute(null);
                return;
            }
            // Enter saves when the theme can be saved (a focused button takes its own Enter).
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                if (vm.SaveCommand.CanExecute(null)) vm.SaveCommand.Execute(null);
                return;
            }
        }
        base.OnKeyDown(e);
    }
}
