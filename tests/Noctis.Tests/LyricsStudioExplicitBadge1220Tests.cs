using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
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

    private static readonly Uri SharedStyles = new("avares://Noctis.UI/Assets/Styles.axaml");

    /// <summary>The icons and the shared styles (the badge classes live there). Each is checked on its
    /// own: other classes load the icons alone, which would make a combined check skip the styles.</summary>
    private static void EnsureAppResources()
    {
        var app = Application.Current!;
        if (!app.Resources.TryGetResource("ChevronDownThinIcon", null, out _))
        {
            app.Resources["InterSemiBold"] = FontFamily.Default;
            app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/"))
            {
                Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml")
            });
        }
        if (!app.Styles.OfType<StyleInclude>().Any(s => s.Source == SharedStyles))
            app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = SharedStyles });
    }

    /// <summary>The badge's left edge and vertical centre in its title's coordinates, less the title text's width and centre.</summary>
    private static (double Gap, double Centre) Place(TextBlock title, string text, Control badge)
    {
        var origin = badge.TranslatePoint(new Point(0, badge.Bounds.Height / 2), title)!.Value;
        var probe = new TextBlock { Text = text, FontSize = title.FontSize, FontWeight = title.FontWeight, FontFamily = title.FontFamily };
        probe.Measure(Size.Infinity);
        return (origin.X - probe.DesiredSize.Width, origin.Y - title.Bounds.Height / 2);
    }

    /// <summary>
    /// The Albums tile's E badge (owner 12-20: "small and the right position just like inside of the
    /// albums section"): the shared compact classes (HighlightTextBlock.CreateExplicitBadge), the
    /// same size and colour, the same distance after the title's last glyph and the same vertical
    /// centre as a HighlightTextBlock title of the same text and font.
    /// </summary>
    private static void AssertAlbumsBadge(TextBlock title, Border badge, string where)
    {
        Assert.True(badge.IsEffectivelyVisible, where + ": badge hidden");
        Assert.Contains("explicit-badge", badge.Classes);
        Assert.Contains("compact", badge.Classes);
        var e = Assert.IsType<TextBlock>(badge.Child);
        Assert.Equal("E", e.Text);
        Assert.Contains("explicit-badge-text", e.Classes);
        Assert.Contains("compact", e.Classes);
        Assert.Equal(8, e.FontSize);
        Assert.Equal(0.9, e.Opacity, 3);

        var tile = new HighlightTextBlock
        {
            DisplayText = title.Text!, IsExplicit = true,
            FontSize = title.FontSize, FontWeight = title.FontWeight, FontFamily = title.FontFamily,
        };
        var host = new Window { Width = 1200, Height = 200, Content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, Children = { tile } } };
        host.Show();
        try
        {
            Settle(host);
            var tileBadge = tile.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("explicit-badge"));
            var tileE = (TextBlock)tileBadge.Child!;
            // The same box (a layout-rounding pixel apart: a grid column rounds the width up).
            Assert.True(Math.Abs(tileBadge.Bounds.Width - badge.Bounds.Width) <= 1 && Math.Abs(tileBadge.Bounds.Height - badge.Bounds.Height) <= 0.5,
                $"{where}: badge {badge.Bounds.Size}, the Albums tile's {tileBadge.Bounds.Size}");
            Assert.Equal(tileBadge.Background, badge.Background);
            Assert.Equal(tileBadge.CornerRadius, badge.CornerRadius);
            Assert.Equal(tileE.Foreground, e.Foreground);
            Assert.Equal(tileE.FontWeight, e.FontWeight);

            var (gap, centre) = Place(title, title.Text!, badge);
            var (tileGap, tileCentre) = Place(tile, title.Text!, tileBadge);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{where}: gap {gap:F2} (tile {tileGap:F2}), centre {centre:F2} (tile {tileCentre:F2}), badge {badge.Bounds.Size} (tile {tileBadge.Bounds.Size}), real text {HeadlessTestApp.RealRendering}");
            // The tile puts the badge at the glyphs' end + 4 rounded to a pixel; a Studio cell at the
            // title's width rounded up + its margin. They agree when the last glyph ends before half a
            // pixel (every title here with real text); past it, or with the stub's whole-pixel text,
            // the Studio badge sits one pixel closer.
            Assert.True(Math.Abs(gap - tileGap) <= (HeadlessTestApp.RealRendering ? 0.5 : 1),
                $"{where}: the badge sits {gap:F2}px after the title, the Albums tile's {tileGap:F2}px (real text: {HeadlessTestApp.RealRendering}; title {title.Bounds.Width:F2} wide, family {title.FontFamily}, badge at {badge.TranslatePoint(default, title)!.Value.X:F2}; tile family {tile.FontFamily}, tile badge at {tileBadge.TranslatePoint(default, tile)!.Value.X:F2})");
            Assert.True(Math.Abs(centre - tileCentre) <= 1,
                $"{where}: the badge's centre is {centre:F2}px off the title's centre, the Albums tile's {tileCentre:F2}px (real text: {HeadlessTestApp.RealRendering})");
        }
        finally { host.Close(); }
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
            Assert.Equal(stepOneGap, gap, 0.5);   // the same gap as step 1
            Assert.Equal(stepOneTextLeft, ballinTitle.TranslatePoint(default, ballinCell)!.Value.X, 0.5);   // the title starts where step 1's does

            // The Albums tile's badge (owner 12-20): its look, its gap, centred on the title's letters.
            AssertAlbumsBadge(TitleOf(stepOneCell, "TitleBox"), stepOne, "step 1 Songs to time");
            AssertAlbumsBadge(ballinTitle, Badge("Ballin"), "step 3 Save");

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
        EnsureAppResources();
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
            AssertAlbumsBadge(ballin, Badge("Ballin"), "Choose songs tab");
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// Step 2: the song's header (an 18 px bold title) and the "Song N of M" list wear the Albums
    /// badge too, at the Albums gap and centred on their titles; the list had no badge at all, and a
    /// long title there trims and keeps it.
    /// </summary>
    [AvaloniaFact]
    public void CheckStep_SongHeaderAndSongList_WearTheAlbumsBadge()
    {
        EnsureAppResources();
        var vm = Studio(Song("Ballin", true), Song("Clean Song", false), Song(LongTitle, true));
        vm.Selected = vm.Queue[0];
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = true };
        var win = new Window { Width = 1000, Height = 800, Content = panel, RequestedThemeVariant = ThemeVariant.Dark };
        win.Show();
        try
        {
            vm.Step = StudioStep.Check;
            Settle(win);
            var head = TitleCell(panel, "SongTitleBox", "Ballin");
            AssertAlbumsBadge(TitleOf(head, "SongTitleBox"), head.Children.OfType<Border>().Single(b => b.Name == "SongExplicitBadge"), "step 2 song header");

            var button = panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SongMenuButton");
            button.Flyout!.ShowAt(button);
            Settle(win);
            var list = panel.FindControl<ListBox>("SongMenuList")!;
            Assert.True(list.IsEffectivelyVisible);
            Border Badge(string title) => TitleCell(list, "MenuTitleBox", title).Children.OfType<Border>().Single(b => b.Name == "MenuExplicitBadge");

            AssertAlbumsBadge(TitleOf(TitleCell(list, "MenuTitleBox", "Ballin"), "MenuTitleBox"), Badge("Ballin"), "step 2 song list");
            Assert.False(Badge("Clean Song").IsVisible);

            var longCell = TitleCell(list, "MenuTitleBox", LongTitle);
            var longTitle = TitleOf(longCell, "MenuTitleBox");
            Assert.True(longTitle.Bounds.Width < NaturalWidth(longTitle) - 20,
                $"the long title is {longTitle.Bounds.Width:F1}px of {NaturalWidth(longTitle):F1}px: not trimmed");
            Assert.True(Badge(LongTitle).IsEffectivelyVisible);
            Assert.True(Badge(LongTitle).Bounds.Right <= longCell.Bounds.Width + 0.5,
                $"badge ends at {Badge(LongTitle).Bounds.Right:F1} of a {longCell.Bounds.Width:F1}px title cell");
            button.Flyout.Hide();
        }
        finally { win.Close(); }
    }

    /// <summary>The pop-up picker (Choose songs from the per-song dialog) wears the Albums badge.</summary>
    [AvaloniaFact]
    public async Task PickerDialog_WearsTheAlbumsBadge()
    {
        EnsureAppResources();
        var lib = new FakeLibraryService();
        var ballin = Song("Ballin", true);
        ballin.Artist = "Boogie";
        lib.TrackList.Add(ballin);
        var vm = new LyricsStudioPickerViewModel(lib, wordTimings: true, detectFormats: t => t.Select(_ => LyricsFormat.Lrc).ToList());
        vm.SearchText = "boogie";
        await vm.SearchRefresh;
        vm.FormatScan.Wait(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        var dialog = new LyricsStudioPickerDialog { DataContext = vm, Width = 640, Height = 720 };
        dialog.Show();
        try
        {
            Settle(dialog);
            var cell = dialog.GetVisualDescendants().OfType<Grid>()
                .Single(g => g.Children.OfType<TextBlock>().FirstOrDefault()?.Text == "Ballin" && g.Children.OfType<Border>().Any(b => b.Classes.Contains("explicit-badge")));
            AssertAlbumsBadge(cell.Children.OfType<TextBlock>().First(), cell.Children.OfType<Border>().Single(), "picker dialog");
        }
        finally { dialog.Close(); }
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
