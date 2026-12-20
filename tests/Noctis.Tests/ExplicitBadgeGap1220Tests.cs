using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-20: dragging an album tile, the chip's E badge sat about twice as far after
/// "Chambea - Single" as the tile's own badge. The chip's title is a TextBlock whose XAML had a
/// line break between its <c>&lt;Run /&gt;</c> and the badge's <c>&lt;InlineUIContainer&gt;</c>;
/// XAML keeps that whitespace as a " " run, so the badge sat one space plus its 6 px margin after
/// the title, where the tile (HighlightTextBlock, built in code) puts it 4 px after. Fourteen titles
/// across the pages used the same pattern. The drag cards of the queue, the mini player's queue and
/// a playlist showed no badge at all though the rows they lift show one.
/// </summary>
public class ExplicitBadgeGap1220Tests
{
    private readonly ITestOutputHelper _o;
    public ExplicitBadgeGap1220Tests(ITestOutputHelper o) => _o = o;

    private static void Pump(int n = 3)
    {
        for (var i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static string Describe(InlineCollection inlines) =>
        string.Join(" | ", inlines.Select(i => i is Run r ? $"Run(\"{r.Text}\")" : i.GetType().Name));

    /// <summary>The badge's left edge in its title block's coordinates.</summary>
    private static double BadgeLeft(TextBlock block, Control badge) => badge.TranslatePoint(default, block)!.Value.X;

    private static double TextWidth(string text, double size, FontWeight weight, FontFamily family)
    {
        var probe = new TextBlock { Text = text, FontSize = size, FontWeight = weight, FontFamily = family };
        probe.Measure(Size.Infinity);
        return probe.DesiredSize.Width;
    }

    /// <summary>The compiled chip title holds the title run and the badge, nothing between them.</summary>
    [AvaloniaFact]
    public void DragChipTitle_HoldsTheTitleRunAndTheBadge_NoSpaceRunBetween()
    {
        var main = new MainWindow();
        try
        {
            var title = main.FindControl<TextBlock>("DragChipTitle")!;
            _o.WriteLine("DragChipTitle inlines: " + Describe(title.Inlines!));
            Assert.Collection(title.Inlines!,
                i => Assert.IsType<Run>(i),
                i => Assert.IsType<InlineUIContainer>(i));
        }
        finally { main.Close(); }
    }

    /// <summary>
    /// Dragging "Chambea - Single" (explicit): the chip's E badge sits exactly as far after the
    /// title as the album tile's (HighlightTextBlock) badge does at the same font.
    /// </summary>
    [AvaloniaFact]
    public void DragChip_EBadge_SitsAsFarAfterTheTitle_AsTheAlbumTilesBadge()
    {
        GenresScrollCostTests.EnsureAppStyles();
        const string name = "Chambea - Single";
        var main = new MainWindow();
        Window? host = null;
        try
        {
            // The chip's title line, filled the way OnDragPreviewStarted fills it.
            var chipTitle = main.FindControl<TextBlock>("DragChipTitle")!;
            chipTitle.Inlines!.OfType<Run>().First().Text = name;
            var chipBadge = main.FindControl<Border>("DragChipExplicit")!;
            chipBadge.IsVisible = true;
            ((Panel)chipTitle.GetLogicalParent()!).Children.Remove(chipTitle);
            chipTitle.Foreground = Brushes.White;

            // The Albums page tile's title (LibraryAlbumsView: 13 px SemiBold HighlightTextBlock).
            var tile = new HighlightTextBlock { DisplayText = name, IsExplicit = true, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White };

            host = new Window
            {
                Width = 600, Height = 200,
                Content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, Children = { chipTitle, tile } },
            };
            host.Show();
            Pump();
            host.UpdateLayout();

            var tileBadge = tile.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("explicit-badge"));
            var titleWidth = TextWidth(name, 13, FontWeight.SemiBold, chipTitle.FontFamily);
            var chipGap = BadgeLeft(chipTitle, chipBadge) - titleWidth;
            var tileGap = BadgeLeft(tile, tileBadge) - titleWidth;
            _o.WriteLine($"real text: {HeadlessTestApp.RealRendering}; title {titleWidth:F2}px; chip gap {chipGap:F2}px, tile gap {tileGap:F2}px");

            Assert.Equal(tileGap, chipGap, 0.25);
            Assert.Equal(tileBadge.Margin, chipBadge.Margin);
        }
        finally
        {
            host?.Close();
            main.Close();
        }
    }

    /// <summary>
    /// A line break between a title's <c>&lt;Run&gt;</c> and its badge's <c>&lt;InlineUIContainer&gt;</c> is a
    /// " " run (the test above shows it on the compiled chip): no desktop view may have one.
    /// </summary>
    [Fact]
    public void NoDesktopView_PutsWhitespaceBetweenATitleRunAndItsBadge()
    {
        var pattern = new Regex(@"(<Run\b[^>]*/>|</Run>)(\s+)<InlineUIContainer\b");
        var hits = new List<string>();
        foreach (var dir in new[] { "src/Noctis", "src/Noctis.UI" })
            foreach (var file in Directory.EnumerateFiles(PluginSandbox.RepoFile(dir), "*.axaml", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(file);
                foreach (Match m in pattern.Matches(text))
                    hits.Add($"{Path.GetFileName(file)}:{text[..m.Index].Count(c => c == '\n') + 1}");
            }
        Assert.True(hits.Count == 0, "Whitespace between a title Run and its E badge (a stray space run) at: " + string.Join(", ", hits));
    }

    /// <summary>
    /// The extra width a " " run adds before an inline badge, per title font the pages use
    /// (13, 13.5, 14 and 16 px SemiBold): the sweep table's "before" minus "after". Probe only.
    /// </summary>
    [AvaloniaFact]
    public void Probe_SpaceRunWidths()
    {
        foreach (var size in new[] { 13.0, 13.5, 14.0, 16.0 })
        {
            double Gap(bool space)
            {
                var badge = new Border { Margin = new Thickness(0), Width = 10, Height = 12 };
                var block = new TextBlock { FontSize = size, FontWeight = FontWeight.SemiBold };
                block.Inlines!.Add(new Run("Chambea - Single"));
                if (space) block.Inlines.Add(new Run(" "));
                block.Inlines.Add(new InlineUIContainer { BaselineAlignment = BaselineAlignment.Center, Child = badge });
                var win = new Window { Width = 600, Height = 100, Content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, Children = { block } } };
                win.Show();
                Pump(1);
                win.UpdateLayout();
                var left = BadgeLeft(block, badge) - TextWidth("Chambea - Single", size, FontWeight.SemiBold, block.FontFamily);
                win.Close();
                return left;
            }
            _o.WriteLine($"{size} px SemiBold: space run adds {Gap(true) - Gap(false):F2} px (real text: {HeadlessTestApp.RealRendering})");
        }
    }

    /// <summary>The E badge (the queue row's "missing file" badge shares the class).</summary>
    private static Border EBadgeIn(Control root) =>
        root.GetLogicalDescendants().OfType<Border>().Single(b => b.Classes.Contains("explicit-badge") && b.Child is TextBlock { Text: "E" });

    private static Track Song(bool isExplicit) => new()
    {
        Id = Guid.NewGuid(), Title = "Chambea", Artist = "Bad Bunny", Album = "Chambea - Single",
        FilePath = "C:/m/chambea.flac", Duration = TimeSpan.FromMinutes(3), IsExplicit = isExplicit,
    };

    /// <summary>The queue's drag card is the row lifted: it shows the row's E badge, the same gap after the title.</summary>
    [AvaloniaFact]
    public void QueueDragCard_ShowsTheRowsEBadge()
    {
        var main = new MainWindow();
        try
        {
            var preview = main.FindControl<Border>("QueueDragPreview")!;
            var badge = EBadgeIn(preview);
            var row = main.FindControl<ListBox>("QueuePopupListBox")!.ItemTemplate!.Build(Song(true))!;
            Assert.Equal(EBadgeIn(row).Margin, badge.Margin);
            Assert.Equal(EBadgeIn(row).Classes.ToArray(), badge.Classes.ToArray());

            preview.DataContext = Song(true);
            Pump(1);
            Assert.True(badge.IsVisible);
            preview.DataContext = Song(false);
            Pump(1);
            Assert.False(badge.IsVisible);
        }
        finally { main.Close(); }
    }

    /// <summary>The mini player's queue drag card shows its row's E badge (4 px after the title, as the row).</summary>
    [AvaloniaFact]
    public void MiniPlayerQueueDragCard_ShowsTheRowsEBadge()
    {
        var mini = new MiniPlayerWindow();
        try
        {
            var preview = mini.FindControl<Border>("MiniQueueDragPreview")!;
            var badge = EBadgeIn(preview);
            Assert.Equal(new Thickness(4, 0, 0, 0), badge.Margin);   // the queue rows' (LeadTailPanel, Margin 4)
            Assert.IsType<LeadTailPanel>(badge.GetLogicalParent());  // trims the title, keeps the badge

            preview.DataContext = Song(true);
            Pump(1);
            Assert.True(badge.IsVisible);
            preview.DataContext = Song(false);
            Pump(1);
            Assert.False(badge.IsVisible);
        }
        finally { mini.Close(); }
    }

    /// <summary>A playlist's drag card is the row lifted: it shows the row's E badge, 6 px after the title as the row.</summary>
    [AvaloniaFact]
    public void PlaylistDragCard_ShowsTheRowsEBadge()
    {
        var view = new PlaylistView();
        var win = new Window { Content = view, Width = 900, Height = 600 };
        try
        {
            var preview = view.FindControl<Border>("PlaylistDragPreview")!;
            var badge = EBadgeIn(preview);
            Assert.Equal(new Thickness(6, 0, 0, 0), badge.Margin);   // the rows' LazyCell badge column (Margin 6)
            Assert.IsType<LeadTailPanel>(badge.GetLogicalParent());

            preview.DataContext = Song(true);
            Pump(1);
            Assert.True(badge.IsVisible);
            preview.DataContext = Song(false);
            Pump(1);
            Assert.False(badge.IsVisible);
        }
        finally { win.Close(); }
    }
}
