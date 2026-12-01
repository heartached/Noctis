using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A popup whose host is made larger than its content asks for (a drop-down as wide as its
/// box, a popup with a set size, a menu with a minimum width) still fills that size at every
/// Interface Size, and its content never comes out larger than the host that clips it
/// (12-01 review of the tooltip edge fix, whose first form aligned popup content top-left and
/// left these cards at their measured size).
/// </summary>
public class PopupHostFillTests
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
    [InlineData(1.0)]
    [InlineData(1.5)]
    public void ComboBoxDropDown_IsAsWideAsItsBox(double factor)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();
        var combo = new ComboBox { Width = 320, ItemsSource = new[] { "a", "b", "c" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Left };
        var win = new Window { Width = 900, Height = 600, Content = new StackPanel { Children = { combo } } };
        try
        {
            UiScale.SetFactor(factor);
            win.Show();
            Pump();
            combo.IsDropDownOpen = true;
            Pump();
            var popup = combo.GetVisualDescendants().OfType<Popup>().First();
            var card = (Control)popup.Child!;
            Assert.True(card.Bounds.Width >= combo.Bounds.Width - 1, $"drop-down card {card.Bounds.Width} narrower than its box {combo.Bounds.Width} at {factor}");
        }
        finally
        {
            combo.IsDropDownOpen = false;
            UiScale.SetFactor(1.0);
            win.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    public void PopupWithASetWidth_ContentFillsIt(double factor)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();
        var anchor = new Button { Content = "x" };
        var card = new Border { Background = Brushes.Red, Child = new TextBlock { Text = "short" } };
        var popup = new Popup { Width = 300, Height = 120, Child = card, PlacementTarget = anchor };
        var win = new Window { Width = 900, Height = 600, Content = new StackPanel { Children = { anchor, popup } } };
        try
        {
            UiScale.SetFactor(factor);
            win.Show();
            Pump();
            popup.IsOpen = true;
            Pump();
            Assert.True(card.Bounds.Width >= 299, $"card {card.Bounds.Width} in a 300 wide popup at {factor}");
            Assert.True(card.Bounds.Height >= 119, $"card {card.Bounds.Height} in a 120 high popup at {factor}");
        }
        finally
        {
            popup.IsOpen = false;
            UiScale.SetFactor(1.0);
            win.Close();
        }
    }

    /// <summary>The scaled content's far corner inside its popup host (it clips).</summary>
    private static void AssertInsideHost(Control card, string what)
    {
        if (card.GetVisualAncestors().OfType<OverlayPopupHost>().FirstOrDefault() is not { } host) return;
        var drawn = card.TranslatePoint(new Point(card.Bounds.Width, card.Bounds.Height), host)!.Value;
        Assert.True(drawn.X <= host.Bounds.Width + 0.01, $"{what} right edge {drawn.X} past the host's {host.Bounds.Width}");
        Assert.True(drawn.Y <= host.Bounds.Height + 0.01, $"{what} bottom edge {drawn.Y} past the host's {host.Bounds.Height}");
    }

    /// <summary>The Settings page's pill drop-downs (Settings > General > Language): the
    /// SettingsView.axaml combo and its pill-list rows, as there.</summary>
    [AvaloniaTheory]
    [InlineData(1.0, false)]
    [InlineData(1.5, false)]
    [InlineData(1.5, true)]
    public void SettingsPillDropDown_IsAsWideAsItsBox_AndInsideItsHost(double factor, bool glass)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();
        var combo = new ComboBox
        {
            Classes = { "pill-list" },
            ItemsSource = new[] { "English", "Deutsch", "Español", "Français", "Italiano", "Nederlands", "Português", "Türkçe" },
            SelectedIndex = 0, MinWidth = 180, CornerRadius = new CornerRadius(999), Padding = new Thickness(14, 8),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var page = new StackPanel { Children = { combo } };
        page.Styles.Add(new Style(x => x.OfType<ComboBox>().Class("pill-list").Descendant().OfType<ComboBoxItem>())
        {
            Setters =
            {
                new Setter(Layoutable.MarginProperty, new Thickness(4, 1)),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 6)),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(999)),
            },
        });
        var win = new Window { Width = 900, Height = 700, Content = page };
        GlassMenus.SetHost(win, true);
        try
        {
            UiScale.SetFactor(factor);
            if (glass) AppGlass.Set(true, Colors.Black, Colors.Black); else AppGlass.Clear();
            win.Show();
            Pump();
            combo.IsDropDownOpen = true;
            Pump();
            var popup = combo.GetVisualDescendants().OfType<Popup>().First();
            var card = (Control)popup.Child!;
            Assert.True(card.Bounds.Width >= combo.Bounds.Width - 1, $"drop-down card {card.Bounds.Width} narrower than its box {combo.Bounds.Width} at {factor}");
            AssertInsideHost(card, "drop-down card");
        }
        finally
        {
            combo.IsDropDownOpen = false;
            AppGlass.Clear();
            UiScale.SetFactor(1.0);
            win.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(1.63)]
    public void ContextMenuWithAMinWidth_KeepsIt_AndStaysInsideItsHost(double factor)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();
        var button = new Button { Content = "More", Width = 90, Height = 40 };
        var menu = new ContextMenu { MinWidth = 260, ItemsSource = new[] { "Play Next", "Add to Playlist" } };
        button.ContextMenu = menu;
        var win = new Window { Width = 900, Height = 700, Content = button };
        GlassMenus.SetHost(win, true);
        try
        {
            UiScale.SetFactor(factor);
            win.Show();
            Pump();
            menu.Open(button);
            Pump();
            Assert.True(menu.Bounds.Width >= 259.5, $"menu {menu.Bounds.Width} under its MinWidth 260 at {factor}");
            AssertInsideHost(menu, "menu");
        }
        finally
        {
            menu.Close();
            UiScale.SetFactor(1.0);
            win.Close();
        }
    }
}
