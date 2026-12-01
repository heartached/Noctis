using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 11-29 (Halil, "Hover Popup small infobox", Interface Size 200 %): the tooltip's
/// right and bottom edge were sliced by its popup host while the interface was scaled (menus and
/// flyouts too), and its text sat high in the card.
/// </summary>
public class TooltipChromeTests
{
    private static void Pump()
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    [AvaloniaTheory]
    [InlineData(1.25, false)]
    [InlineData(1.5, false)]
    [InlineData(2.0, false)]
    [InlineData(1.63, false)]   // 200 % capped by the window's minimum layout size
    [InlineData(1.25, true)]
    [InlineData(1.5, true)]
    [InlineData(2.0, true)]
    public void ScaledTooltip_FitsInsideItsPopupHost(double factor, bool glass)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();
        var button = new Button { Content = "Filter", Width = 90, Height = 40 };
        // Text whose width is not a whole number of pixels at 100 %.
        var tip = new ToolTip { Content = "Filter · All · All" };
        ToolTip.SetTip(button, tip);
        var win = new Window { Width = 800, Height = 500, Content = button };
        GlassMenus.SetHost(win, true);
        try
        {
            UiScale.SetFactor(factor);
            if (glass) AppGlass.Set(true, Colors.Black, Colors.Black); else AppGlass.Clear();
            win.Show();
            Pump();
            ToolTip.SetIsOpen(button, true);
            Pump();

            var host = tip.GetVisualAncestors().OfType<OverlayPopupHost>().Single();
            var scaler = tip.GetVisualAncestors().OfType<LayoutTransformControl>().First();
            Assert.Equal(factor, scaler.LayoutTransform!.Value.M11, 3);
            // The card as drawn: its bounds through the scale, in host coordinates.
            var drawn = tip.TranslatePoint(new Point(tip.Bounds.Width, tip.Bounds.Height), host)!.Value;
            // Was (1.5): a 97 x 29 card arranged at 98 x 30, drawn 147 x 45 in a 146 x 44 host.
            Assert.True(drawn.X <= host.Bounds.Width + 0.01, $"card right edge {drawn.X} past the host's {host.Bounds.Width}");
            Assert.True(drawn.Y <= host.Bounds.Height + 0.01, $"card bottom edge {drawn.Y} past the host's {host.Bounds.Height}");
            // And it is not shrunk below the size it measured.
            Assert.True(tip.Bounds.Width >= tip.DesiredSize.Width - 0.01 && tip.Bounds.Height >= tip.DesiredSize.Height - 0.01,
                $"card {tip.Bounds.Size} under its measured {tip.DesiredSize}");
        }
        finally
        {
            ToolTip.SetIsOpen(button, false);
            AppGlass.Clear();
            UiScale.SetFactor(1.0);
            win.Close();
        }
    }

    /// <summary>The same popup host carries every menu and flyout card: none may come out
    /// larger than the host that clips it.</summary>
    [AvaloniaTheory]
    [InlineData(1.25, false)]
    [InlineData(1.5, false)]
    [InlineData(1.63, false)]
    [InlineData(1.5, true)]
    public void ScaledMenuAndFlyout_FitInsideTheirPopupHost(double factor, bool glass)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();
        var button = new Button { Content = "More", Width = 90, Height = 40 };
        var menu = new ContextMenu { ItemsSource = new[] { "Play Next", "Add to Playlist", "Show in Folder" } };
        button.ContextMenu = menu;
        var flyoutCard = new Border { Padding = new Thickness(9.3), Child = new TextBlock { Text = "Sources · 3 of 7" } };
        var flyout = new Flyout { Content = flyoutCard };
        var win = new Window { Width = 800, Height = 600, Content = button };
        GlassMenus.SetHost(win, true);
        try
        {
            UiScale.SetFactor(factor);
            if (glass) AppGlass.Set(true, Colors.Black, Colors.Black); else AppGlass.Clear();
            win.Show();
            Pump();

            menu.Open(button);
            Pump();
            AssertFits(menu, "menu");
            menu.Close();
            Pump();

            flyout.ShowAt(button);
            Pump();
            AssertFits(flyoutCard.GetVisualAncestors().OfType<FlyoutPresenter>().First(), "flyout");
            flyout.Hide();
            Pump();
        }
        finally
        {
            AppGlass.Clear();
            UiScale.SetFactor(1.0);
            win.Close();
        }

        static void AssertFits(Control card, string what)
        {
            var host = card.GetVisualAncestors().OfType<OverlayPopupHost>().Single();
            var drawn = card.TranslatePoint(new Point(card.Bounds.Width, card.Bounds.Height), host)!.Value;
            Assert.True(drawn.X <= host.Bounds.Width + 0.01, $"{what} right edge {drawn.X} past the host's {host.Bounds.Width}");
            Assert.True(drawn.Y <= host.Bounds.Height + 0.01, $"{what} bottom edge {drawn.Y} past the host's {host.Bounds.Height}");
        }
    }

    [AvaloniaFact]
    public void TooltipPadding_IsEvenTopAndBottom()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var button = new Button { Content = "Play", Width = 90, Height = 40 };
        var tip = new ToolTip { Content = "Play" };
        ToolTip.SetTip(button, tip);
        var win = new Window { Width = 400, Height = 300, Content = button };
        try
        {
            win.Show();
            ToolTip.SetIsOpen(button, true);
            Pump();
            // Was 8,5,8,7 (Fluent): the text sat 1px high in the card, 2px at 200 %.
            Assert.Equal(tip.Padding.Top, tip.Padding.Bottom);
            Assert.Equal(12, tip.Padding.Top + tip.Padding.Bottom);   // the card keeps its height
        }
        finally
        {
            ToolTip.SetIsOpen(button, false);
            win.Close();
        }
    }
}
