using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord (Halil 12-15, "Stats page overlap. The things get masked on overflow"): the
/// Library card's Formats rows are buttons (GitHub #281) and took the app-wide
/// Button:pointerover grow (scale 1.045). A row is as wide as its column, so the hovered row
/// grew ~13 px past each side: its fill ran over the audio-quality bar and "96,4% lossless"
/// beside it, and the grown text was cut at the column's edges ("FLAC" read "AC", the count
/// lost its end). The rows now keep their size and show the hover fill only.
/// </summary>
public class StatisticsFormatRowHover1216Tests
{
    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static async Task SettleAsync(int ms)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static Rect BoundsIn(Visual v, Visual root)
        => new Rect(v.Bounds.Size).TransformToAABB(v.TransformToVisual(root)!.Value);

    [AvaloniaTheory]
    [InlineData(1300)] // formats beside the library figures
    [InlineData(700)]  // stacked under them
    public async Task HoveredFormatRow_StaysInsideItsColumn(double width)
    {
        EnsureAppStyles();
        var seed = StatisticsRevampShotsTests.Build(600, 40, 20, hiRes: 300, lossy: 30, liked: 5, plays: 200, days: 30, playlists: 0);
        var vm = new StatisticsViewModel(seed.Library, new StatisticsNumbersTests.History(seed.Events));
        var view = new StatisticsView { DataContext = vm };
        var window = new Window { Width = width, Height = 1600, Content = view };
        window.Show();
        await vm.RefreshAsync();
        await SettleAsync(200);

        var facts = view.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "LibraryFacts");
        var grid = view.GetVisualDescendants().OfType<Grid>().Single(c => c.Name == "LibraryGrid");
        var column = BoundsIn(facts, grid);
        var rows = facts.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("stats-format") && b.IsEffectivelyVisible).ToList();
        Assert.True(rows.Count >= 3, $"only {rows.Count} format rows");

        foreach (var row in rows)
        {
            var rest = BoundsIn(row, grid);
            ((IPseudoClasses)row.Classes).Add(":pointerover");
            await SettleAsync(250);
            var hovered = BoundsIn(row, grid);
            ((IPseudoClasses)row.Classes).Remove(":pointerover");
            await SettleAsync(150);

            // The rows reach 6 px into the card's padding on purpose (their fill's inset); a
            // hovered row stays where it rests.
            Assert.Equal(rest.Width, hovered.Width, 0.5);
            Assert.True(hovered.X >= column.X - 6.5 && hovered.Right <= column.Right + 6.5,
                $"hovered row {hovered.X:0.#}..{hovered.Right:0.#} left its column {column.X:0.#}..{column.Right:0.#}");
        }
        window.Close();
    }
}
