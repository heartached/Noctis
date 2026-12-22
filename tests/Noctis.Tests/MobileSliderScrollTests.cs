using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Mobile.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Scrolling phone Settings with a finger that lands on a slider: Now Playing's Brightness went from 0
/// to -30 on the Android 15 emulator (12-17). The page scrolls and the setting stays.
/// </summary>
public class MobileSliderScrollTests
{
    private static (Window Window, ScrollViewer Scroll, SmoothSlider Slider) Page(bool guarded = true)
    {
        var slider = new SmoothSlider { Minimum = -50, Maximum = 50, Step = 5, SteppedValue = 0, Height = 44, Margin = new Thickness(0, 300, 0, 2000) };
        SliderScrollGuard.SetIsEnabled(slider, guarded);
        var scroll = new ScrollViewer { Content = slider };
        var window = new Window { Width = 400, Height = 800, Content = scroll };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, scroll, slider);
    }

    private static void Drag(Window window, Point from, Vector step, int steps)
    {
        var finger = window.TouchBegin(from);
        for (var i = 1; i <= steps; i++)
        {
            window.TouchMove(finger, from + step * i);
            Dispatcher.UIThread.RunJobs();
        }
        window.TouchEnd(finger, from + step * steps);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void ScrollingThePage_FromTheSlider_LeavesTheSetting()
    {
        var (window, scroll, slider) = Page();
        Drag(window, new Point(80, 322), new Vector(0, -15), 12);
        Assert.True(scroll.Offset.Y > 50, $"scrolled {scroll.Offset.Y}");
        Assert.Equal(0, slider.SteppedValue);
        window.Close();
    }

    [AvaloniaFact]
    public void ATap_AndASidewaysDrag_StillSetIt()
    {
        var (window, _, slider) = Page();
        Drag(window, new Point(80, 322), default, 0);
        Assert.True(slider.SteppedValue < -20, $"tap {slider.SteppedValue}");
        var tapped = slider.SteppedValue;
        Drag(window, new Point(80, 322), new Vector(15, 0), 12);
        Assert.True(slider.SteppedValue > tapped, $"drag {slider.SteppedValue}");
        window.Close();
    }

    /// <summary>What the guard is for: Avalonia's slider alone keeps the press's value.</summary>
    [AvaloniaFact]
    public void WithoutTheGuard_TheSettingMoves()
    {
        var (window, _, slider) = Page(guarded: false);
        Drag(window, new Point(80, 322), new Vector(0, -15), 12);
        Assert.NotEqual(0, slider.SteppedValue);
        window.Close();
    }
}
