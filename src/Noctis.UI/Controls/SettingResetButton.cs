using System;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Noctis.Controls;

/// <summary>
/// Per-setting "Reset" pill for a slider or numeric setting (GitHub #300). Bind <see cref="Value"/>
/// to the same setting as the slider and set <see cref="DefaultValue"/>; the button fades in only
/// while the value differs from the default and clicking it writes the default back. Always laid
/// out, so the row never reflows as it comes and goes.
/// <para>It also gives the slider beside it (the first one in the same panel) the double-click
/// reset: a double click on the knob writes the same default. The Kawarp, album tile size,
/// silence level and fade sliders had no double-click reset at all, so "double-click the knob"
/// worked on some sliders and silently did nothing on others.</para>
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

    /// <summary>True while the value is not the default: the button shows and can be pressed.</summary>
    public bool IsCustom => Math.Abs(Value - DefaultValue) > Tolerance;

    protected override Type StyleKeyOverride => typeof(Button);

    private Slider? _slider;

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
        Reset();
    }

    /// <summary>Writes the default back to the bound setting.</summary>
    public void Reset() => SetCurrentValue(ValueProperty, DefaultValue);

    protected override void OnAttachedToLogicalTree(Avalonia.LogicalTree.LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        _slider = (Parent as Panel)?.Children.OfType<Slider>().FirstOrDefault();
        _slider?.AddHandler(InputElement.DoubleTappedEvent, OnSliderDoubleTapped);
    }

    protected override void OnDetachedFromLogicalTree(Avalonia.LogicalTree.LogicalTreeAttachmentEventArgs e)
    {
        _slider?.RemoveHandler(InputElement.DoubleTappedEvent, OnSliderDoubleTapped);
        _slider = null;
        base.OnDetachedFromLogicalTree(e);
    }

    // Only the knob: the first click on the line already moved the knob under the pointer, and
    // a quick double click meant as two nudges elsewhere on the line must not reset.
    private void OnSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source || source.FindAncestorOfType<Thumb>(includeSelf: true) == null) return;
        Reset();
        e.Handled = true;
    }

    private void Refresh()
    {
        var custom = IsCustom;
        IsEnabled = custom;
        Opacity = custom ? 1 : 0;
    }
}
