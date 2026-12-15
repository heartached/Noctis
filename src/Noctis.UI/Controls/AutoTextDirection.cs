using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.LogicalTree;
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
/// A line built from Runs ("{loc} " + a bound count) has no Text: its direction comes from the
/// Runs' text together, and follows a Run's text as it changes (12-13: such lines stayed left to
/// right in Persian; the sleep timer line had been rewritten as one Text to get round it).
/// Whatever decides the direction, a left-to-right line keeps a Persian or Arabic word with a
/// joiner (ZWNJ) in order: "Love می‌خواهم", an English lyric line with a Persian word showed its
/// halves swapped (<see cref="TextDirection.IsolateJoinedRightToLeft"/>).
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
        TextBlock.InlinesProperty.Changed.AddClassHandler<TextBlock>((t, _) =>
        {
            if (t.GetValue(IsEnabledProperty)) Update(t);
        });
        // A direction set elsewhere (a lyric line's binding, an ancestor's) can make it left to right.
        Visual.FlowDirectionProperty.Changed.AddClassHandler<TextBlock>((t, _) =>
        {
            if (t.GetValue(IsEnabledProperty)) KeepJoinedWordsInOrder(t);
        });
        // A Run's text arrives or changes (a binding), or an inline joins or leaves its line.
        Run.TextProperty.Changed.AddClassHandler<Run>((run, _) => UpdateLineOf(run));
        StyledElement.ParentProperty.Changed.AddClassHandler<Inline>((_, e) =>
        {
            UpdateLineOf(e.OldValue as ILogical);
            UpdateLineOf(e.NewValue as ILogical);
        });
    }

    /// <summary>The TextBlock an inline (or the TextBlock itself) belongs to, re-read.</summary>
    private static void UpdateLineOf(ILogical? element)
    {
        for (var v = element; v != null; v = v.LogicalParent)
        {
            if (v is TextBlock t)
            {
                if (t.GetValue(IsEnabledProperty)) Update(t);
                return;
            }
            if (v is not Inline) return;   // a Run outside any TextBlock line
        }
    }

    /// <summary>What the line reads: its Text, or its Runs' text when it is built from inlines.</summary>
    internal static string? TextOf(TextBlock t) => t.Inlines is { Count: > 0 } inlines ? inlines.Text : t.Text;

    private static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is TextBlock t) Update(t);
    }

    internal static void Update(TextBlock t)
    {
        UpdateDirection(t);
        KeepJoinedWordsInOrder(t);
    }

    /// <summary>A left-to-right line's Persian or Arabic words with a joiner, isolated so they keep
    /// their order. SetCurrentValue: a binding on Text stays and its next value is isolated again.</summary>
    private static void KeepJoinedWordsInOrder(TextBlock t)
    {
        if (t.FlowDirection != FlowDirection.LeftToRight || t.Inlines is { Count: > 0 }) return;
        var text = t.Text;
        var isolated = TextDirection.IsolateJoinedRightToLeft(text);
        if (!ReferenceEquals(isolated, text)) t.SetCurrentValue(TextBlock.TextProperty, isolated);
    }

    private static void UpdateDirection(TextBlock t)
    {
        var turned = t.GetValue(IntendedAlignmentProperty) is not null;
        // Someone else sets this text's direction (a binding, a style, code): theirs to decide.
        if (!turned && t.IsSet(Visual.FlowDirectionProperty)) return;

        var layout = t.GetVisualParent()?.FlowDirection ?? FlowDirection.LeftToRight;
        var own = TextDirection.FirstStrong(TextOf(t));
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
