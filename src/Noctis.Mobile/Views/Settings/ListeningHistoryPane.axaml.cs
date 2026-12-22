using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Noctis.Mobile.ViewModels;

namespace Noctis.Mobile.Views;

/// <summary>
/// Listening History inside the Settings sheet. The log is read again each time the page comes
/// into view (the numbers are a week's, and plays have landed since it was last open). A tap on
/// This Week's card outside the day bars shows the week again.
/// </summary>
public partial class ListeningHistoryPane : UserControl
{
    public ListeningHistoryPane()
    {
        InitializeComponent();
        WeekCard.Tapped += OnWeekCardTapped;
        // First layout, rotation, another language's wider chips.
        PeriodScroll.ScrollChanged += (_, e) =>
        {
            if (e.ExtentDelta != default || e.ViewportDelta != default) ShowSelectedPeriod();
        };
    }

    /// <summary>The chosen period whole in its row: All Time, the default, is the last of five chips
    /// and opened cut off at the right edge (12-17).</summary>
    private void ShowSelectedPeriod()
    {
        if (PeriodChips.Children.FirstOrDefault(c => c.Classes.Contains("selected")) is not { } chip) return;
        var inset = PeriodChips.Margin.Left;
        var left = chip.Bounds.X + PeriodChips.Bounds.X - inset;
        var right = chip.Bounds.Right + PeriodChips.Bounds.X + inset;
        var x = PeriodScroll.Offset.X;
        if (right > x + PeriodScroll.Viewport.Width) x = right - PeriodScroll.Viewport.Width;
        if (left < x) x = left;
        PeriodScroll.Offset = PeriodScroll.Offset.WithX(x);
    }

    private void OnWeekCardTapped(object? sender, TappedEventArgs e)
    {
        // A day bar is a button with its own command; this is the rest of the card.
        for (var v = e.Source as Visual; v != null && v != WeekCard; v = v.GetVisualParent())
            if (v is Button) return;
        (DataContext as ListeningHistoryViewModel)?.ClearDayCommand.Execute(null);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        (DataContext as ListeningHistoryViewModel)?.Shown();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>())
            (DataContext as ListeningHistoryViewModel)?.Shown();
    }
}
