using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Noctis.Helpers;

/// <summary>
/// For a row whose tooltip only repeats its own label (the sidebar rows): the tooltip opens
/// only while the label cannot be read in the row itself, that is while the label is hidden
/// (sidebar collapsed to icons) or cut short with an ellipsis. With the label fully on screen
/// the tooltip would say the same thing again and cover the row below it.
/// </summary>
public static class LabelTip
{
    /// <summary>True on the element that carries <c>ToolTip.Tip</c>: the tip is held back while
    /// a text block inside the element shows the same text in full.</summary>
    public static readonly AttachedProperty<bool> OnlyWhenCutProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("OnlyWhenCut", typeof(LabelTip));

    static LabelTip()
    {
        OnlyWhenCutProperty.Changed.AddClassHandler<Control>((host, e) =>
        {
            ToolTip.RemoveToolTipOpeningHandler(host, OnOpening);
            if (e.NewValue is true) ToolTip.AddToolTipOpeningHandler(host, OnOpening);
        });
    }

    public static bool GetOnlyWhenCut(Control element) => element.GetValue(OnlyWhenCutProperty);
    public static void SetOnlyWhenCut(Control element, bool value) => element.SetValue(OnlyWhenCutProperty, value);

    private static void OnOpening(object? sender, CancelRoutedEventArgs e)
    {
        if (sender is Control host && LabelIsReadable(host)) e.Cancel = true;
    }

    /// <summary>Whether a text block inside <paramref name="host"/> shows the host's tooltip
    /// text, visible and not trimmed.</summary>
    internal static bool LabelIsReadable(Control host)
    {
        if (ToolTip.GetTip(host) is not string tip || tip.Length == 0) return false;
        foreach (var visual in host.GetVisualDescendants())
        {
            if (visual is not TextBlock label || !string.Equals(label.Text, tip, StringComparison.Ordinal)) continue;
            if (!label.IsEffectivelyVisible || label.Bounds.Width <= 0) return false;
            foreach (var line in label.TextLayout.TextLines)
                if (line.HasCollapsed) return false;
            return true;
        }
        return false;
    }
}
