using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 (after the "clip" merge changed how scaled popups lay out, PopupScaleFit): the playlist
/// page's options menu and its Sort menu open at Interface Size 100 % and 150 % with every item's
/// text whole inside the card, and the card inside its popup.
/// </summary>
public class PlaylistMenusScaleTests
{
    private readonly ITestOutputHelper _o;
    public PlaylistMenusScaleTests(ITestOutputHelper o) => _o = o;

    private static void Pump(int n = 6)
    {
        for (var i = 0; i < n; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    private static Popup PopupOf(FlyoutBase flyout)
        => (Popup)typeof(PopupFlyoutBase).GetProperty("Popup", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public)!.GetValue(flyout)!;

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    public async Task PageMenus_FitTheirCards(double factor)
    {
        UiScale.Install();
        UiScale.SetFactor(factor);
        var (win, view, _, _) = await PlaylistScrollLayoutCycleTests.Mount(PlaylistScrollLayoutCycleTests.AlbumRunTracks(12));
        try
        {
            Pump();
            var buttons = view.GetVisualDescendants().OfType<Button>().Where(b => b.Flyout is MenuFlyout).ToList();
            Assert.Equal(2, buttons.Count); // "..." options and Sort
            foreach (var (button, name) in buttons.Zip(new[] { "options", "sort" }))
            {
                var flyout = (MenuFlyout)button.Flyout!;
                flyout.ShowAt(button);
                Pump();
                var popup = PopupOf(flyout);
                Assert.True(popup.IsOpen, $"{name} did not open");
                var card = (Control)popup.Child!;
                var host = card.GetVisualAncestors().OfType<Control>().Last();
                _o.WriteLine($"{name} @{factor}: card {card.Bounds.Width:0.#}x{card.Bounds.Height:0.#} host {host.GetType().Name} {host.Bounds.Width:0.#}x{host.Bounds.Height:0.#}");
                Assert.True(card.Bounds.Width <= host.Bounds.Width + 1 && card.Bounds.Height <= host.Bounds.Height + 1,
                    $"{name} at {factor}: card {card.Bounds.Size} larger than its popup {host.Bounds.Size}");
                var texts = card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).ToList();
                Assert.NotEmpty(texts);
                foreach (var text in texts)
                    Assert.True(text.Bounds.Width + 0.5 >= text.DesiredSize.Width - text.Margin.Left - text.Margin.Right,
                        $"{name} at {factor}: '{text.Text}' cut ({text.Bounds.Width:0.#} < {text.DesiredSize.Width:0.#})");
                flyout.Hide();
                Pump();
            }
        }
        finally
        {
            UiScale.SetFactor(1.0);
            win.Close();
        }
    }
}
