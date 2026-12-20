using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Threading;
using Noctis.Controls;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-20, found live: the Cover Flow titles' E badge got a -2 px margin (the marquee's own 6 px
/// gap made the Albums tile's 4), and the marquee left that margin out of the width it works
/// out for itself. The text then measured 2 px wider than it is drawn, which is over the 1 px
/// overflow threshold: a title that fits "overflowed", the loop copy came up, the viewport
/// changed, the recalculation ran again, for ever. The window stopped taking clicks and its
/// close request while one core laid the page out (seen with an explicit song in Cascade and
/// on a hovered Collage tile). The margin now counts.
/// </summary>
public class MarqueeInlineMargin1220Tests
{
    [AvaloniaTheory]
    [InlineData(-2)]
    [InlineData(0)]
    [InlineData(5)]
    public async Task ATitleThatFits_WithAMarginOnItsBadge_NeitherScrollsNorKeepsLayingOut(double margin)
    {
        var badge = new Border { Width = 13, Height = 12, Margin = new Thickness(margin, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var marquee = new MarqueeTextBlock
        {
            Text = "Janice STFU", FontSize = 13, IsCoverFlow = true,
            HorizontalAlignment = HorizontalAlignment.Left, InlineContent = badge,
        };
        var window = new Window { Width = 600, Height = 200, Content = new StackPanel { Children = { marquee } } };
        window.Show();
        try
        {
            for (var i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); }
            Assert.True(badge.IsEffectivelyVisible);
            Assert.False(marquee.IsScrolling);

            // Settled: nothing re-posts a recalculation, so no further layout pass runs.
            var passes = 0;
            marquee.LayoutUpdated += (_, _) => passes++;
            for (var i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); }
            Assert.Equal(0, passes);

            // The whole title is drawn, with the badge right after it.
            var text = Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(marquee).OfType<TextBlock>(), t => t.IsVisible);
            Assert.True(double.IsNaN(text.Width), $"the title was cut to {text.Width}");
            var textRight = text.TranslatePoint(new Point(text.Bounds.Width, 0), marquee)!.Value.X;
            var badgeLeft = badge.TranslatePoint(default, marquee)!.Value.X;
            Assert.InRange(badgeLeft - textRight, 6 + margin - 0.5, 6 + margin + 0.5);
        }
        finally { window.Close(); }
    }
}
