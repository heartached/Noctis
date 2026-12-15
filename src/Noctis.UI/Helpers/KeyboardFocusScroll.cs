using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Noctis.Helpers;

/// <summary>
/// A page ScrollViewer that follows focus only when the keyboard moved it (GitHub #223).
/// Avalonia's ScrollViewer brings every newly focused descendant into view
/// (BringIntoViewOnFocusChange, on by default), including focus a window restores when it is
/// activated again. On the artist page the clicked tab button keeps focus while the page is
/// scrolled with the wheel and a tile is right-clicked; closing the modal Edit Info (or Find
/// Lyrics) window handed focus back to that button, and the page scrolled up to show it.
/// Tab and arrow-key focus still scroll the focused control into view, as before.
/// On the phone (<see cref="IsEnabledProperty"/>, set by the page-scroll style) a tap focuses
/// the row it lands on as the finger lifts: a row half under the header scrolled fully into view
/// as its page slid in, and the list came back that much lower on Back (S23, Settings › Theme,
/// 12-14).
/// </summary>
public static class KeyboardFocusScroll
{
    /// <summary>Applies the rule from a style (the phone's page-scroll ScrollViewers).</summary>
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, bool>("IsEnabled", typeof(KeyboardFocusScroll));

    public static bool GetIsEnabled(ScrollViewer element) => element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(ScrollViewer element, bool value) => element.SetValue(IsEnabledProperty, value);

    static KeyboardFocusScroll()
    {
        IsEnabledProperty.Changed.AddClassHandler<ScrollViewer>((viewer, args) =>
        {
            viewer.RemoveHandler(InputElement.GotFocusEvent, OnGotFocus);
            if (args.GetNewValue<bool>()) Apply(viewer);
            else viewer.ClearValue(ScrollViewer.BringIntoViewOnFocusChangeProperty);
        });
    }

    public static void Apply(ScrollViewer viewer)
    {
        viewer.BringIntoViewOnFocusChange = false;
        viewer.AddHandler(InputElement.GotFocusEvent, OnGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static void OnGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional && e.Source is Control focused)
            focused.BringIntoView();
    }
}
