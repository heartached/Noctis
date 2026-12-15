using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Noctis.Controls;

namespace Noctis.Views;

/// <summary>
/// The "Discard changes?" question of the pill pop-ups that save (owner 12-11: their footers
/// became a check and an X; the X or Esc with unsaved edits asks first, so an edit is never
/// lost or saved by accident). The host window calls <see cref="Show"/> instead of closing,
/// routes Esc to <see cref="KeepEditing"/> while <see cref="IsOpen"/>, and closes itself (dropping
/// the edit) on <see cref="Discarded"/>.
/// </summary>
public partial class DiscardQuestion : UserControl
{
    public static readonly StyledProperty<string?> BodyProperty =
        AvaloniaProperty.Register<DiscardQuestion, string?>(nameof(Body));

    /// <summary>The line under "Discard changes?" (what will be lost).</summary>
    public string? Body
    {
        get => GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    /// <summary>Where Keep Editing puts the focus when it was not in a text field before (the
    /// X was clicked, which takes the focus): the pop-up's main editor.</summary>
    public Control? FocusOnKeep { get; set; }

    /// <summary>Discard was pressed: the host closes without saving.</summary>
    public event EventHandler? Discarded;

    /// <summary>Up or opening; false from the moment it starts to close.</summary>
    public bool IsOpen { get; private set; }

    private IInputElement? _focusBefore;
    private int _generation;

    // For the tests: the parts the motion moves.
    internal Border DimLayer => Dim;
    internal Border CardLayer => Card;

    public DiscardQuestion()
    {
        InitializeComponent();
        PillDialogHost.PrepareInnerCard(Dim, Card);
        // Hidden once the close has faded the card out (no timer: it ends with the motion).
        Card.PropertyChanged += (_, e) =>
        {
            if (e.Property == OpacityProperty && !IsOpen && Card.Opacity <= 0) IsVisible = false;
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BodyProperty) BodyText.Text = change.GetNewValue<string?>();
    }

    /// <summary>Opens the question with the pop-up's own open motion; the focus leaves the field
    /// being edited (so typing stops there) and comes back on Keep Editing.</summary>
    public void Show()
    {
        IsOpen = true;
        var generation = ++_generation;
        _focusBefore = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        IsHitTestVisible = true;
        IsVisible = true;
        // A transition on a control that has not been drawn yet jumps to its end (12-11,
        // measured: shown and moved in one step, it went from 0 to 1 at once). So the question
        // is drawn once at its hidden pose first, and moves after that frame (a Loaded post
        // runs after the frame is drawn).
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _generation || !IsOpen) return;
            PillDialogHost.AnimateInnerCard(Dim, Card, show: true);
        }, DispatcherPriority.Loaded);
        // A plain focus: a Tab-style focus drew a square white ring on the round pill.
        KeepEditingButton.Focus();
    }

    /// <summary>Closes the question with the pop-up's close motion and hides it when the card
    /// has faded out; clicks go through the fading dim meanwhile.</summary>
    public void KeepEditing()
    {
        IsOpen = false;
        _generation++; // a fade-in still waiting for its frame does not start
        IsHitTestVisible = false;
        PillDialogHost.AnimateInnerCard(Dim, Card, show: false);
        // Closed before it began to fade in: nothing to fade out.
        if (Card.Opacity <= 0) IsVisible = false;
        if (_focusBefore is TextBox) _focusBefore.Focus();
        else FocusOnKeep?.Focus();
        _focusBefore = null;
    }

    private void OnKeepEditingClick(object? sender, RoutedEventArgs e) => KeepEditing();

    private void OnDiscardClick(object? sender, RoutedEventArgs e) => Discarded?.Invoke(this, EventArgs.Empty);
}
