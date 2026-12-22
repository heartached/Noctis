using Avalonia;
using Avalonia.Controls;

namespace Noctis.Views;

public partial class TopBarView : UserControl
{
    /// <summary>
    /// Room kept free at both ends of the bar (the wider of what sits at its left and at its
    /// right: the corner buttons, the window's own buttons). The title is centred between the
    /// two, so it stays in the bar's middle and trims before it reaches them.
    /// </summary>
    public static readonly StyledProperty<double> SideInsetProperty =
        AvaloniaProperty.Register<TopBarView, double>(nameof(SideInset));

    public TopBarView()
    {
        InitializeComponent();
    }

    public double SideInset
    {
        get => GetValue(SideInsetProperty);
        set => SetValue(SideInsetProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SideInsetProperty && TitleArea is { } area)
        {
            var inset = double.IsFinite(SideInset) && SideInset > 0 ? SideInset : 0;
            area.Margin = new Thickness(inset, 0, inset, 0);
        }
    }
}
