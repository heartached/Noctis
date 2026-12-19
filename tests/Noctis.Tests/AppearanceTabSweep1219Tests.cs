using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>12-19 Settings sweep, Appearance tab.</summary>
public class AppearanceTabSweep1219Tests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "noctis-appearance-1219-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private SettingsViewModel CreateSettings() => new(
        new PersistenceService(_root), new FakeLibraryService(), new FakeHistoryLog());

    /// <summary>The 40 px colour disc of a swatch / the custom tile, as laid out on screen
    /// (render transforms included), relative to <paramref name="relativeTo"/>.</summary>
    private static Rect DiscRect(Control owner, Visual relativeTo)
    {
        var disc = owner.GetVisualDescendants().OfType<Border>()
            .First(b => b.Width == 40 && b.Height == 40 && b.IsEffectivelyVisible);
        var topLeft = disc.TranslatePoint(default, relativeTo)!.Value;
        var bottomRight = disc.TranslatePoint(new Point(disc.Bounds.Width, disc.Bounds.Height), relativeTo)!.Value;
        return new Rect(topLeft, bottomRight);
    }

    /// <summary>
    /// Settings › Appearance › Accent Colour in a narrow window (the window's 780 px minimum, or
    /// a larger Interface Size): the 12-column swatch grid's cells got narrower than the
    /// swatches' fixed 44 px, so each 40 px disc ran into its neighbour and the custom-colour
    /// tile hung past the card's right edge. The swatches shrink with their cells now, and
    /// keep their full size where there is room.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(780)]
    [InlineData(1000)]
    public async Task AccentSwatches_NeverOverlap_AndKeepFullSizeWhereThereIsRoom(double width)
    {
        var vm = CreateSettings();
        await vm.LoadAsync();
        vm.SelectedSettingsTab = SettingsViewModel.TabAppearance;
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = width, Height = 720, Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var panel = view.FindControl<StackPanel>("AppearanceTabPanel")!;
            var swatches = panel.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("accent-swatch")).ToList();
            Assert.Equal(App.AccentPresets.Count, swatches.Count);
            var picker = panel.GetVisualDescendants().OfType<ColorPickerFlyout>().Single();
            var card = picker.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-card"));

            var discs = swatches.Select(s => DiscRect(s, panel)).ToList();
            var custom = DiscRect(picker, panel);
            var all = new List<Rect>(discs) { custom };
            for (var i = 0; i < all.Count; i++)
                for (var j = i + 1; j < all.Count; j++)
                {
                    var overlap = all[i].Intersect(all[j]);
                    Assert.False(overlap.Width > 0.5 && overlap.Height > 0.5,
                        $"disc {i} {all[i]} overlaps disc {j} {all[j]} at width {width}");
                }

            // The custom tile is the 12th cell of the last row, inside the card.
            var cardRight = card.TranslatePoint(new Point(card.Bounds.Width, 0), panel)!.Value.X;
            Assert.True(custom.Right <= cardRight + 0.5, $"custom tile right {custom.Right} past the card's {cardRight}");
            Assert.InRange(custom.Top - discs[^1].Top, -1.5, 1.5);
            Assert.True(custom.Left >= discs[^1].Right);

            // Round, and the same size as the swatches.
            Assert.Equal(custom.Width, discs[0].Width, 1);
            Assert.All(all, r => Assert.Equal(r.Width, r.Height, 1));
            if (width >= 1000) Assert.All(all, r => Assert.Equal(40, r.Width, 1));
        }
        finally { window.Close(); }
    }
}
