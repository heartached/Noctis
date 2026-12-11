using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;

namespace Noctis.Controls;

/// <summary>
/// Per-setting "Reset" pill for a slider or numeric setting. Bind <see cref="Value"/> to the same
/// setting as the slider and set <see cref="DefaultValue"/>; the button fades in only while the
/// value differs from the default and clicking it writes the default back. Always laid out, so
/// the row never reflows as it comes and goes.
/// </summary>
public class SettingResetButton : Button
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<SettingResetButton, double>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> DefaultValueProperty =
        AvaloniaProperty.Register<SettingResetButton, double>(nameof(DefaultValue));

    /// <summary>Values closer than this to the default count as default (slider steps and float noise).</summary>
    public static readonly StyledProperty<double> ToleranceProperty =
        AvaloniaProperty.Register<SettingResetButton, double>(nameof(Tolerance), 0.0005);

    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double DefaultValue { get => GetValue(DefaultValueProperty); set => SetValue(DefaultValueProperty, value); }
    public double Tolerance { get => GetValue(ToleranceProperty); set => SetValue(ToleranceProperty, value); }

    protected override Type StyleKeyOverride => typeof(Button);

    public SettingResetButton()
    {
        Classes.Add("pill");
        FontSize = 12;
        Padding = new Thickness(14, 6);
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        Margin = new Thickness(12, 0, 0, 0);
        Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new CubicEaseOut() },
        };
        Refresh();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == DefaultValueProperty || change.Property == ToleranceProperty)
            Refresh();
    }

    protected override void OnClick()
    {
        base.OnClick();
        SetCurrentValue(ValueProperty, DefaultValue);
    }

    private void Refresh()
    {
        var custom = Math.Abs(Value - DefaultValue) > Tolerance;
        IsEnabled = custom;
        Opacity = custom ? 1 : 0;
    }
}
