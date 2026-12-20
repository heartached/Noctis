using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services.Lyrics;
using Noctis.Services.LyricsStudio;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-20: Lyrics Studio's step 3 (Save) listed explicit songs with no E badge, though step 1
/// shows one right after the title. Every Studio list now shows it the same way: right after the
/// title, and a long title trims with an ellipsis so its badge stays in the row.
/// </summary>
public class LyricsStudioExplicitBadge1220Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "noctis-studio-ebadge-" + Guid.NewGuid().ToString("N"));

    public LyricsStudioExplicitBadge1220Tests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    // Longer than any row at 1000 px with real fonts too (NOCTIS_TEST_SKIA=1).
    private const string LongTitle = "Look Back at It (A Very Long Title That Has To Trim Before The Badge, Extended Remix Version) [feat. Someone With A Long Name, Another Featured Artist and A Third One] - Deluxe Edition Bonus Track";

    private Track Song(string title, bool isExplicit) => new()
    {
        Title = title, Artist = "A Boogie wit da Hoodie", Album = "Hoodie SZN", IsExplicit = isExplicit,
        FilePath = Path.Combine(_root, Guid.NewGuid().ToString("N")[..8] + ".mp3"), Duration = TimeSpan.FromMinutes(3),
    };

    private LyricsStudioViewModel Studio(params Track[] tracks)
    {
        var vm = new LyricsStudioViewModel(tracks, new IdleEngine(_root), new LyricsWriter(null!, null), new FakeLibraryService(), null,
            () => new AppSettings(), _ => { });
        vm.Confirm = _ => Task.FromResult(true);
        return vm;
    }

    private static void EnsureAppResources()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("ChevronDownThinIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/"))
        {
            Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml")
        });
    }

    private static void Settle(TopLevel top)
    {
        for (var i = 0; i < 6; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            top.UpdateLayout();
        }
    }

    private static double NaturalWidth(TextBlock shown)
    {
        var probe = new TextBlock { Text = shown.Text, FontSize = shown.FontSize, FontWeight = shown.FontWeight, FontFamily = shown.FontFamily };
        probe.Measure(Size.Infinity);
        return probe.DesiredSize.Width;
    }

    /// <summary>The title cell (Auto,Auto grid: title box, badge) whose title reads <paramref name="title"/>.</summary>
    private static Grid TitleCell(Control root, string boxName, string title) => root.GetVisualDescendants().OfType<Grid>()
        .Where(g => g.IsEffectivelyVisible)
        .Single(g => g.Children.OfType<Border>().FirstOrDefault(b => b.Name == boxName)?.Child is TextBlock { Text: var t } && t == title);

    private static TextBlock TitleOf(Grid cell, string boxName) => (TextBlock)cell.Children.OfType<Border>().Single(b => b.Name == boxName).Child!;

    /// <summary>The title text's right edge in its cell's coordinates.</summary>
    private static double TextRight(TextBlock title, Grid cell) => title.TranslatePoint(new Point(title.Bounds.Width, 0), cell)!.Value.X;

    /// <summary>
    /// Step 3 shows the same E badge as step 1, in both groups ("To save" and "Not timed yet"): right
    /// after the title, the same gap and the same look, none on a clean song; a long title trims
    /// with an ellipsis and keeps its badge inside the row.
    /// </summary>
    [AvaloniaFact]
    public void SaveStep_ShowsStepOnesEBadge_RightAfterExplicitTitles_InBothGroups()
    {
        EnsureAppResources();
        var ballin = Song("Ballin", true);
        var clean = Song("Clean Song", false);
        var longOne = Song(LongTitle, true);
        var cleanLater = Song("Not Yet Clean", false);
        var vm = Studio(ballin, clean, longOne, cleanLater);
        vm.Queue[0].Status = LyricsStudioViewModel.StudioStatus.Checked;
        vm.Queue[1].Status = LyricsStudioViewModel.StudioStatus.Checked;
        // Queue[2] and Queue[3] stay Waiting: "Not timed yet".

        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = true };
        var win = new Window { Width = 1000, Height = 800, Content = panel, RequestedThemeVariant = ThemeVariant.Dark };
        win.Show();
        try
        {
            Settle(win);
            // Step 1's badge, to compare the look.
            vm.Step = StudioStep.Pick;
            Settle(win);
            var stepOne = TitleCell(panel, "TitleBox", "Ballin").Children.OfType<Border>().Single(b => b.Name == "ExplicitBadge");
            Assert.True(stepOne.IsEffectivelyVisible);
            var stepOneCell = TitleCell(panel, "TitleBox", "Ballin");
            var stepOneGap = stepOne.Bounds.Left - TextRight(TitleOf(stepOneCell, "TitleBox"), stepOneCell);
            var stepOneTextLeft = TitleOf(stepOneCell, "TitleBox").TranslatePoint(default, stepOneCell)!.Value.X;

            vm.Step = StudioStep.Save;
            Settle(win);
            Assert.Contains(vm.Results, r => r.Group?.Title == Noctis.Localization.Loc.T("LyricsStudio.GroupToSave"));
            Assert.Contains(vm.Results, r => r.Group?.Title == Noctis.Localization.Loc.T("LyricsStudio.GroupNotTimed"));
            var results = panel.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "ResultsList");

            Border Badge(string title) => TitleCell(results, "ResultTitleBox", title).Children.OfType<Border>().Single(b => b.Name == "ResultExplicitBadge");

            // To save: explicit has it, clean does not.
            Assert.True(Badge("Ballin").IsEffectivelyVisible);
            Assert.False(Badge("Clean Song").IsVisible);
            // Not timed yet: the same.
            Assert.True(Badge(LongTitle).IsEffectivelyVisible);
            Assert.False(Badge("Not Yet Clean").IsVisible);

            // Right after the title, the same gap as step 1.
            var ballinCell = TitleCell(results, "ResultTitleBox", "Ballin");
            var ballinTitle = TitleOf(ballinCell, "ResultTitleBox");
            Assert.True(ballinTitle.Bounds.Width >= NaturalWidth(ballinTitle) - 0.5);       // short title shows whole
            var gap = Badge("Ballin").Bounds.Left - TextRight(ballinTitle, ballinCell);
            Assert.Equal(stepOneGap, gap, 0.5);
            Assert.Equal(stepOneTextLeft, ballinTitle.TranslatePoint(default, ballinCell)!.Value.X, 0.5);   // the title starts where step 1's does

            // Same look as step 1's badge.
            var b = Badge("Ballin");
            Assert.Equal(stepOne.Background, b.Background);
            Assert.Equal(stepOne.CornerRadius, b.CornerRadius);
            Assert.Equal(stepOne.Padding, b.Padding);
            Assert.Equal(stepOne.Bounds.Size, b.Bounds.Size);
            Assert.Equal(((TextBlock)stepOne.Child!).FontSize, ((TextBlock)b.Child!).FontSize);
            Assert.Equal(((TextBlock)stepOne.Child!).FontWeight, ((TextBlock)b.Child!).FontWeight);

            // A long title trims and its badge stays inside the title column, right after it.
            var longCell = TitleCell(results, "ResultTitleBox", LongTitle);
            var longTitle = TitleOf(longCell, "ResultTitleBox");
            var longBadge = Badge(LongTitle);
            Assert.True(longTitle.Bounds.Width < NaturalWidth(longTitle) - 20,
                $"the long title is {longTitle.Bounds.Width:F1}px of {NaturalWidth(longTitle):F1}px: not trimmed");
            Assert.True(longBadge.Bounds.Width > 0);
            Assert.True(longBadge.Bounds.Right <= longCell.Bounds.Width + 0.5,
                $"badge ends at {longBadge.Bounds.Right:F1} of a {longCell.Bounds.Width:F1}px title cell");
            Assert.Equal(longCell.Children[0].Bounds.Right + longBadge.Margin.Left, longBadge.Bounds.Left, 1.0);   // a layout-rounding pixel
            var column = (Control)longCell.GetVisualParent()!;
            Assert.True(longCell.Bounds.Width <= column.Bounds.Width + 0.5);
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// The sidebar page's own "Choose songs" list (step 1's "Add songs" tab) put the title and its
    /// badge in a horizontal StackPanel: a StackPanel measures its children unbounded, so a long
    /// title never trimmed and pushed its badge out of the title column. It trims now, as the
    /// pop-up picker's rows do, and the badge stays right after it.
    /// </summary>
    [AvaloniaFact]
    public void ChooseSongsTab_LongExplicitTitle_Trims_AndKeepsItsBadge()
    {
        GenresScrollCostTests.EnsureAppStyles();
        var tracks = new[] { Song("Ballin", true), Song(LongTitle, true), Song("Clean Song", false) };
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var studio = new LyricsStudioViewModel(tracks, new IdleEngine(_root), new LyricsWriter(null!, null), new FakeLibraryService(), player,
            () => new AppSettings { LyricsStudioWordTimings = true }, _ => { });
        studio.Confirm = _ => Task.FromResult(true);
        var page = new LyricsStudioPageViewModel(new FakeLibraryService(), () => true, _ => studio) { Studio = studio };
        var deadline = Environment.TickCount64 + 5000;
        while (!page.Picker.SuggestionsLoad.IsCompleted && Environment.TickCount64 < deadline) Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
        foreach (var t in tracks)
            page.Picker.Results.Add(new LyricsStudioPickRow
            {
                IsAlbum = false, Title = t.Title, Subtitle = $"{t.Artist} · {t.Album}", IsExplicit = t.IsExplicit, Tracks = new[] { t }, StateText = "LRC",
            });
        var view = new LyricsStudioView { DataContext = page };
        var win = new Window { Width = 1000, Height = 900, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
        win.Show();
        try
        {
            Settle(win);
            view.GetVisualDescendants().OfType<RadioButton>().Single(r => r.Name == "AddTab").IsChecked = true;
            Settle(win);
            var list = view.GetVisualDescendants().OfType<ItemsControl>().Single(c => ReferenceEquals(c.ItemsSource, page.Picker.Results));

            TextBlock Title(string title) => list.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == title && t.IsEffectivelyVisible);
            Border Badge(string title) => ((Control)Title(title).GetVisualParent()!).GetVisualChildren().OfType<Border>().Single(b => b.Classes.Contains("explicit-badge"));

            Assert.True(Badge("Ballin").IsEffectivelyVisible);
            Assert.False(Badge("Clean Song").IsVisible);

            var longTitle = Title(LongTitle);
            var longBadge = Badge(LongTitle);
            var line = (Control)longTitle.GetVisualParent()!;
            var column = (Control)line.GetVisualParent()!;   // the row's title column
            Assert.True(longTitle.Bounds.Width < NaturalWidth(longTitle) - 20,
                $"the long title is {longTitle.Bounds.Width:F1}px of {NaturalWidth(longTitle):F1}px: not trimmed");
            Assert.True(longBadge.IsEffectivelyVisible);
            Assert.True(line.Bounds.Left + longBadge.Bounds.Right <= column.Bounds.Width + 0.5,
                $"badge ends at {line.Bounds.Left + longBadge.Bounds.Right:F1} of a {column.Bounds.Width:F1}px title column");
            Assert.Equal(longTitle.Bounds.Right + longBadge.Margin.Left, longBadge.Bounds.Left, 1.0);

            var ballin = Title("Ballin");
            Assert.Equal(ballin.Bounds.Right + Badge("Ballin").Margin.Left, Badge("Ballin").Bounds.Left, 1);
            Assert.Equal(6, Badge("Ballin").Bounds.Left - ballin.Bounds.Right, 0.5);   // the pop-up picker's gap
        }
        finally { win.Close(); }
    }

    private sealed class IdleEngine(string root) : ILyricsStudioEngine
    {
        public bool HasFfmpeg => true;
        public WhisperModelManager Models { get; } = StudioTestModel.Installed(root);
        public IDisposable OpenSession(WhisperModelSize model) => new Handle();
        public Task<LyricsStudioResult> ProcessAsync(Track track, LyricsStudioOptions options, IProgress<LyricsStudioProgress>? progress, CancellationToken ct) =>
            throw new NotSupportedException("never runs a song");
        private sealed class Handle : IDisposable { public void Dispose() { } }
    }
}
