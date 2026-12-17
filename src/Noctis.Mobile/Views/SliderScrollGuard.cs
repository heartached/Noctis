using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Noctis.Mobile.Views;

/// <summary>
/// A slider inside a scrolling page: a finger that lands on it and goes on to scroll the page leaves
/// the setting alone, as Android's own sliders do. Avalonia's Slider moves to the finger on the press,
/// and the page's scroll then takes the gesture away, which left Now Playing's Brightness at -30 after
/// scrolling past it (12-17). The value from before the press goes back when the gesture is taken.
/// </summary>
public static class SliderScrollGuard
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Slider, bool>("IsEnabled", typeof(SliderScrollGuard));

    /// <summary>The value before the finger that is down now; null with none down.</summary>
    private static readonly AttachedProperty<double?> BeforeProperty =
        AvaloniaProperty.RegisterAttached<Slider, double?>("Before", typeof(SliderScrollGuard));

    public static bool GetIsEnabled(Slider slider) => slider.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(Slider slider, bool value) => slider.SetValue(IsEnabledProperty, value);

    static SliderScrollGuard()
    {
        IsEnabledProperty.Changed.AddClassHandler<Slider>((slider, e) =>
        {
            slider.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
            slider.RemoveHandler(InputElement.PointerReleasedEvent, OnReleased);
            slider.RemoveHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost);
            if (e.NewValue is not true) return;
            // Tunnel: before the slider's own press handler moves the value.
            slider.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            slider.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            slider.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Direct, handledEventsToo: true);
        });
    }

    private static void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Slider slider && e.Pointer.Type == PointerType.Touch) slider.SetValue(BeforeProperty, slider.Value);
    }

    // Lifted on the slider: the value stays, and the capture lost that follows is no scroll.
    private static void OnReleased(object? sender, PointerReleasedEventArgs e) =>
        (sender as Slider)?.SetValue(BeforeProperty, null);

    private static void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (sender is not Slider slider || slider.GetValue(BeforeProperty) is not { } before) return;
        slider.SetValue(BeforeProperty, null);
        slider.SetCurrentValue(Slider.ValueProperty, before);
    }
}
