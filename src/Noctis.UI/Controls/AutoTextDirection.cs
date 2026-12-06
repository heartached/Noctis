using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Noctis.Controls;

/// <summary>
/// A Persian or Arabic text in the desktop's left-to-right layout reads as a right-to-left
/// paragraph (its first strong letter, <see cref="TextDirection.FirstStrong"/>) while it keeps to
/// the layout's edge. Laid out left to right, every UI string in those languages broke: a
/// sentence's closing "." "…" "؟" ":" went to its right end, where a right-to-left reader starts,
/// and "{0} آهنگ" with 12 showed the count after the word. The app is not mirrored; only the
/// text's own order changes (the phone does the same, Noctis.Mobile BidiText, and mirrors too).
/// A TextBlock whose FlowDirection is set by its own XAML (lyrics, a biography) is left to that.
/// Latin text in the left-to-right layout is untouched.
/// </summary>
public static class AutoTextDirection
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, bool>("IsEnabled", typeof(AutoTextDirection));

    /// <summary>The alignment the text had before this turned it, while it is turned.</summary>
    private static readonly AttachedProperty<TextAlignment?> IntendedAlignmentProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, TextAlignment?>("IntendedAlignment", typeof(AutoTextDirection));

    public static bool GetIsEnabled(TextBlock t) => t.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(TextBlock t, bool value) => t.SetValue(IsEnabledProperty, value);

    static AutoTextDirection()
    {
        IsEnabledProperty.Changed.AddClassHandler<TextBlock>((t, e) =>
        {
            if (e.NewValue is true)
            {
                t.AttachedToVisualTree += OnAttached;
                Update(t);
            }
            else
            {
                t.AttachedToVisualTree -= OnAttached;
                Restore(t);
            }
        });
        TextBlock.TextProperty.Changed.AddClassHandler<TextBlock>((t, _) =>
        {
            if (t.GetValue(IsEnabledProperty)) Update(t);
        });
    }

    private static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is TextBlock t) Update(t);
    }

    internal static void Update(TextBlock t)
    {
        var turned = t.GetValue(IntendedAlignmentProperty) is not null;
        // Someone else sets this text's direction (a binding, a style, code): theirs to decide.
        if (!turned && t.IsSet(Visual.FlowDirectionProperty)) return;

        var layout = t.GetVisualParent()?.FlowDirection ?? FlowDirection.LeftToRight;
        var own = TextDirection.FirstStrong(t.Text);
        if (own is not { } direction || direction == layout)
        {
            Restore(t);
            return;
        }
        if (!turned) t.SetValue(IntendedAlignmentProperty, t.TextAlignment);
        t.FlowDirection = direction;
        // Start and End follow the text's direction: swapped, the text stays at the layout's edge.
        t.SetCurrentValue(TextBlock.TextAlignmentProperty, t.GetValue(IntendedAlignmentProperty) switch
        {
            TextAlignment.Start => TextAlignment.End,
            TextAlignment.End => TextAlignment.Start,
            { } other => other,
            null => TextAlignment.End,
        });
    }

    private static void Restore(TextBlock t)
    {
        if (t.GetValue(IntendedAlignmentProperty) is not { } intended) return;
        t.ClearValue(Visual.FlowDirectionProperty);
        t.SetCurrentValue(TextBlock.TextAlignmentProperty, intended);
        t.ClearValue(IntendedAlignmentProperty);
    }
}
