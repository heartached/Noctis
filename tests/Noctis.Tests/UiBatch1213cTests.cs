using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-13 (third UI batch): measured fixes for bugs left after the day's batches.
/// </summary>
public class UiBatch1213cTests
{
    // ── 1. A marquee under a translucent parent drawn fainter while it scrolls ──

    /// <summary>White text on black under a parent at Opacity 0.5, real Skia (NOCTIS_TEST_SKIA=1): a
    /// title that scrolls (edge fade on) is as bright at its unfaded start as one that fits. Before,
    /// the scrolling one peaked near a quarter (the parent's Opacity applied again with the mask).
    /// The parent's Opacity is also set after the lap started (the Cover Flow link's hover).</summary>
    [AvaloniaFact]
    public void Marquee_UnderTranslucentParent_SameBrightnessWhileScrolling()
    {
        if (!HeadlessTestApp.RealRendering) return; // needs real Skia drawing
        var still = new Noctis.Controls.MarqueeTextBlock { Text = "WWW", FontSize = 40, Foreground = Brushes.White, MaxDisplayWidth = 300 };
        var moving = new Noctis.Controls.MarqueeTextBlock { Text = new string('W', 30), FontSize = 40, Foreground = Brushes.White, MaxDisplayWidth = 300 };
        var stillParent = new Border { Opacity = 0.5, Child = still, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        var movingParent = new Border { Child = moving, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        var panel = new StackPanel { Spacing = 30, Margin = new Thickness(20), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        panel.Children.Add(stillParent);
        panel.Children.Add(movingParent);
        var win = new Window { Width = 500, Height = 300, Background = Brushes.Black, Content = panel };
        win.Show();
        try
        {
            ArtistAboutSheetTests.PumpFor(300);
            Assert.NotNull(((Border)moving.Content!).OpacityMask);
            movingParent.Opacity = 0.5; // like a hover, after the fade is on
            ArtistAboutSheetTests.PumpFor(100);
            var a = still.TranslatePoint(default, win)!.Value;
            var b = moving.TranslatePoint(default, win)!.Value;
            var stillMax = UiBatch1213Tests.Brightest(win, new Rect(a.X, a.Y, still.Bounds.Width, still.Bounds.Height));
            var movingMax = UiBatch1213Tests.Brightest(win, new Rect(b.X, b.Y, 120, moving.Bounds.Height));
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13c_measure.txt"),
                $"marquee under parent 0.5: fitting peak {stillMax}, scrolling peak {movingMax}\n");
            Assert.InRange(stillMax, 110, 145);
            Assert.True(Math.Abs(movingMax - stillMax) <= 6, $"scrolling {movingMax} vs fitting {stillMax}");
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>Headless: while the fade is on, the translucent parent's own parent is asked to draw it
    /// as a layer; back to its own setting once the parent is opaque again, the text fits, or the
    /// marquee leaves the tree.</summary>
    [AvaloniaFact]
    public void Marquee_AsksForALayerOnlyWhileFadedUnderATranslucentParent()
    {
        var m = new Noctis.Controls.MarqueeTextBlock { Text = new string('W', 40), FontSize = 30, MaxDisplayWidth = 200 };
        var parent = new Border { Child = m };
        var grand = new Border { Child = parent };
        var win = new Window { Width = 400, Height = 200, Content = grand };
        win.Show();
        try
        {
            ArtistAboutSheetTests.Pump(6);
            Assert.NotNull(((Border)m.Content!).OpacityMask);
            Assert.Empty(m.GroupingParents);
            Assert.Null(RenderOptions.GetRequiresFullOpacityHandling(grand));

            parent.Opacity = 0.7;
            Assert.Equal(new Visual[] { grand }, m.GroupingParents);
            Assert.True(RenderOptions.GetRequiresFullOpacityHandling(grand));

            parent.Opacity = 1;
            Assert.Empty(m.GroupingParents);
            Assert.Null(RenderOptions.GetRequiresFullOpacityHandling(grand));

            parent.Opacity = 0.7;
            m.Text = "W";
            ArtistAboutSheetTests.Pump(6);
            Assert.Null(((Border)m.Content!).OpacityMask);
            Assert.Empty(m.GroupingParents);
            Assert.Null(RenderOptions.GetRequiresFullOpacityHandling(grand));

            m.Text = new string('W', 40);
            ArtistAboutSheetTests.Pump(6);
            Assert.True(RenderOptions.GetRequiresFullOpacityHandling(grand));
            parent.Child = null;
            Assert.Empty(m.GroupingParents);
            Assert.Null(RenderOptions.GetRequiresFullOpacityHandling(grand));
        }
        finally
        {
            win.Close();
        }
    }
}
