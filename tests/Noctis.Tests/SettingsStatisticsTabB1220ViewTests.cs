using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-20, Settings › Statistics in design B: the placements. The header's period pill left
/// of the close button; Overview's time large at the left and four figures in two rows at the
/// right, the 24 hour bars with the busiest one in the accent and the axis under its own hours;
/// Top played's three columns side by side in the design's shares (a long name ellipsizes, never
/// widens its column; one under the other on a narrow sheet; mirrored right to left); Library's
/// two rows of four over the quality bar; History's rows with Clear history under the card. At
/// the smallest window and at 125 % nothing runs past the tab's edge. Search finds the cards and
/// Enter opens their sub-tab. With NOCTIS_TEST_SKIA=1 and NOCTIS_STATSB_SHOTS set to a folder,
/// <see cref="Shots"/> renders the four sub-tabs to PNG (dark, light, Persian).
/// </summary>
[Collection("Localization")]
public class SettingsStatisticsTabB1220ViewTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "statsbv-" + Guid.NewGuid().ToString("N"));
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private Window? _window;

    public SettingsStatisticsTabB1220ViewTests(ITestOutputHelper o)
    {
        _o = o;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
    }

    public void Dispose()
    {
        _window?.Close();
        CultureInfo.CurrentCulture = _culture;
        try { Directory.Delete(_root, true); } catch { }
    }

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void Wait(Task task)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted && sw.ElapsedMilliseconds < 10_000) Pump(10);
        task.GetAwaiter().GetResult();
    }

    /// <summary>Settings on its Statistics tab, the fixture's figures in, <paramref name="sub"/> picked.</summary>
    private (SettingsView View, SettingsViewModel Vm, Control Panel) Open(double width, string sub, double height = 900,
        double renderScale = 1, double uiScale = 1, bool rtl = false, bool longNames = false, string? culture = null, bool rtlWindow = false)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var f = new SettingsStatisticsTabB1220Tests.Fixture(longNames);
        var vm = new SettingsViewModel(new PersistenceService(_root), f.Library, new StatisticsNumbersTests.History(f.Events))
        {
            StatsNow = () => SettingsStatisticsTabB1220Tests.Now,
        };
        Wait(vm.LoadAsync());
        // Loading applies the saved language (English): the picture's language after it.
        if (culture is not null) Loc.Instance.SetCulture(culture);
        vm.SelectedSettingsTab = SettingsViewModel.TabStatistics;
        vm.SelectSubTab(SettingsViewModel.TabStatistics, sub);
        // Right to left on the view itself (as the app's language sets it): its mirror is then a
        // transform the view's points go through on their way to the window.
        var view = new SettingsView { DataContext = vm, FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight };
        Control root = uiScale == 1 ? view : new LayoutTransformControl { LayoutTransform = new ScaleTransform(uiScale, uiScale), Child = view };
        _window = new Window
        {
            Width = width, Height = height, Content = root,
            FlowDirection = rtlWindow ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
        };
        if (renderScale != 1) _window.SetRenderScaling(renderScale);
        _window.Show();
        Pump(50);
        Wait(vm.RefreshLibraryStatsAsync());
        Pump(400);
        return (view, vm, view.StatisticsTabPanel);
    }

    private static T Named<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    private static Rect In(Control c, Visual to)
    {
        var a = c.TranslatePoint(new Point(0, 0), to)!.Value;
        var b = c.TranslatePoint(new Point(c.Bounds.Width, c.Bounds.Height), to)!.Value;
        return new Rect(new Point(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), new Point(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));
    }

    /// <summary>Visible text that runs past the tab's right or left edge, or is cut inside its own box.</summary>
    private static List<string> Overflow(Control panel)
    {
        var edge = In(panel, panel);
        return panel.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.Bounds.Width > 0)
            .Select(t => (t.Text, Box: In(t, panel)))
            .Where(x => x.Box.Right > edge.Right + 0.5 || x.Box.Left < edge.Left - 0.5)
            .Select(x => $"\"{x.Text}\" {x.Box.Left:0}..{x.Box.Right:0} (tab {edge.Left:0}..{edge.Right:0})")
            .ToList();
    }

    [AvaloniaFact]
    public void Header_PeriodPill_SitsLeftOfTheCloseButton_OnStatisticsOnly()
    {
        var (view, vm, _) = Open(1000, SettingsViewModel.SubStatisticsOverview);
        var pill = Named<ComboBox>(view, "StatsPeriodPicker");
        var close = view.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("settings-close"));
        Assert.True(pill.IsEffectivelyVisible);
        var p = In(pill, view);
        var c = In(close, view);
        Assert.True(p.Right <= c.Left, $"pill {p} close {c}");
        Assert.InRange(c.Left - p.Right, 8, 16);
        Assert.InRange(p.Center.Y - c.Center.Y, -1, 1);
        Assert.Equal("All Time", ((StatsPeriodOption)pill.SelectedItem!).Label);

        // Picking a period in the pill is the view model's period.
        pill.SelectedItem = vm.StatsPeriodOptions.First(o => o.Period == ListeningPeriod.ThisYear);
        Assert.Equal(ListeningPeriod.ThisYear, vm.StatsPeriod);

        vm.SelectedSettingsTab = SettingsViewModel.TabAudio;
        Pump(50);
        Assert.False(pill.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void Overview_TimeLeft_FourFiguresRight_BarsAndAxisUnderTheirHours()
    {
        var (view, vm, panel) = Open(1000, SettingsViewModel.SubStatisticsOverview);
        var story = Named<Border>(panel, "StatsStoryCard");
        var listening = Named<Border>(panel, "StatsListeningCard");
        var hours = Named<Border>(panel, "StatsHoursCard");
        Assert.True(story.IsEffectivelyVisible && listening.IsEffectivelyVisible && hours.IsEffectivelyVisible);
        Assert.True(In(story, panel).Bottom <= In(listening, panel).Top);
        Assert.InRange(In(listening, panel).Top - In(story, panel).Bottom, 9.5, 10.5); // 10 apart
        Assert.InRange(In(hours, panel).Top - In(listening, panel).Bottom, 9.5, 10.5);
        // The cards are the Settings cards of every other tab (not a size of their own).
        Assert.Equal(new CornerRadius(24), listening.CornerRadius);
        Assert.Equal(new Thickness(22, 16), listening.Padding);

        // Time listened, large, at the left: its numbers 44, its units 20 (the app's own words).
        var time = Named<StatsDurationText>(panel, "StatsTimeListened");
        Assert.Equal("31 min", vm.TimeListened);
        Assert.Equal("31 min", string.Concat(time.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)));
        var plays = Named<TextBlock>(panel, "StatsPlaysFigure");
        var days = Named<TextBlock>(panel, "StatsDaysFigure");
        var streak = Named<TextBlock>(panel, "StatsStreakFigure");
        var liked = Named<TextBlock>(panel, "StatsLikedFigure");
        Assert.Equal(("11", "9", "3 days", "1"), (plays.Text, days.Text, streak.Text, liked.Text));
        Assert.True(In(time, panel).Right < In(plays, panel).Left);
        // Two rows of two: Plays | Days with music over Longest streak | Liked songs.
        Assert.Equal(In(plays, panel).Top, In(days, panel).Top, 1);
        Assert.Equal(In(streak, panel).Top, In(liked, panel).Top, 1);
        Assert.True(In(plays, panel).Left < In(days, panel).Left);
        Assert.Equal(In(plays, panel).Left, In(streak, panel).Left, 1);
        Assert.True(In(streak, panel).Top > In(plays, panel).Bottom);

        // 24 bars, 96 high at the busiest hour (8 PM here), in the accent; the axis under 0, 6, 12, 18, 23.
        var list = Named<ItemsControl>(panel, "StatsHourBarsList");
        var cells = list.GetVisualDescendants().OfType<ContentPresenter>().Where(c => c.DataContext is StatsHourBar).ToList();
        Assert.Equal(24, cells.Count);
        var bars = cells.ToDictionary(c => ((StatsHourBar)c.DataContext!).Hour,
            c => c.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("stats-bar")));
        Assert.Equal(96, bars[20].Bounds.Height, 1);
        Assert.Contains("peak", bars[20].Classes);
        Assert.Single(bars.Values, b => b.Classes.Contains("peak"));
        Assert.Equal(48, bars[23].Bounds.Height, 1); // 2 of 4
        Assert.Equal(0, bars[3].Bounds.Height, 1);
        var gap = In(bars[1], panel).Left - In(bars[0], panel).Right;
        Assert.InRange(gap, 4.5, 5.5);
        Assert.Equal("Most played at 8 PM", Named<TextBlock>(panel, "StatsPeakHour").Text);

        var axis = Named<Grid>(panel, "StatsHourAxis").Children.OfType<TextBlock>().ToList();
        Assert.Equal(new[] { "12 AM", "6 AM", "12 PM", "6 PM", "11 PM" }, axis.Select(t => t.Text));
        Assert.InRange(In(axis[0], panel).Left - In(bars[0], panel).Left, -0.5, 0.5);
        Assert.InRange(In(axis[4], panel).Right - In(bars[23], panel).Right, -0.5, 0.5);
        foreach (var (label, hour) in new[] { (axis[1], 6), (axis[2], 12), (axis[3], 18) })
            Assert.InRange(In(label, panel).Center.X - In(bars[hour], panel).Center.X, -1, 1);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TopPlayed_ThreeColumnsInTheDesignsShares_LongNamesEllipsize(bool longNames)
    {
        var (view, vm, panel) = Open(1000, SettingsViewModel.SubStatisticsTop, longNames: longNames);
        var columns = Named<Grid>(panel, "StatsTopColumns").Children.OfType<StackPanel>().ToList();
        Assert.Equal(3, columns.Count);
        var boxes = columns.Select(c => In(c, panel)).ToList();
        Assert.Equal(boxes[0].Top, boxes[1].Top, 1);
        Assert.Equal(boxes[0].Top, boxes[2].Top, 1);
        Assert.True(boxes[0].Right < boxes[1].Left && boxes[1].Right < boxes[2].Left);
        // 1 : 1.2 : 1.1, whatever the names.
        Assert.InRange(boxes[1].Width / boxes[0].Width, 1.19, 1.21);
        Assert.InRange(boxes[2].Width / boxes[0].Width, 1.09, 1.11);
        Assert.InRange(boxes[1].Left - boxes[0].Right, 21.5, 22.5);

        var rows = panel.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("stats-row") && b.IsEffectivelyVisible).ToList();
        Assert.Equal(4 + 2 + 4, rows.Count);
        Assert.All(rows, r => Assert.Equal(44, r.Bounds.Height, 1));
        var thumbs = panel.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("stats-thumb") && b.IsEffectivelyVisible).ToList();
        Assert.All(thumbs, t => Assert.Equal((32.0, 32.0), (t.Bounds.Width, t.Bounds.Height)));
        Assert.All(thumbs.Where(t => t.Classes.Contains("round")), t => Assert.Equal(new CornerRadius(16), t.CornerRadius));
        Assert.Equal(4, thumbs.Count(t => t.Classes.Contains("round")));

        // Every name inside its own column, ellipsized when long.
        for (var i = 0; i < 3; i++)
        {
            foreach (var t in columns[i].GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
            {
                var b = In(t, panel);
                Assert.True(b.Right <= boxes[i].Right + 0.5 && b.Left >= boxes[i].Left - 0.5, $"\"{t.Text}\" {b} out of column {i} {boxes[i]}");
            }
        }
        if (longNames)
        {
            var name = columns[0].GetVisualDescendants().OfType<TextBlock>().First(t => t.Text!.StartsWith("Ann "));
            Assert.Equal(TextTrimming.CharacterEllipsis, name.TextTrimming);
            Assert.True(name.DesiredSize.Width <= boxes[0].Width);
            // An artist row has no second line of its own: a long name takes it (seen live: "Michael
            // Ja..." was cut at ten letters beside free room), and the row keeps its 44 px.
            Assert.Equal(TextWrapping.Wrap, name.TextWrapping);
            Assert.Equal(2, name.MaxLines);
            Assert.InRange(name.Bounds.Height, 26, 34);
        }
        // Plays right-aligned at the column's end.
        var plays = columns[1].GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("stats-plays")).ToList();
        Assert.All(plays, p => Assert.InRange(boxes[1].Right - In(p, panel).Right, -0.5, 0.5));
        Assert.Equal(new[] { "9", "1" }, plays.Select(p => p.Text));

        var viewAll = Named<Button>(panel, "StatsViewAllButton");
        Assert.True(viewAll.IsEffectivelyVisible);
        Assert.InRange(In(panel, panel).Right - In(viewAll, panel).Right, -0.5, 0.5);
        Assert.True(In(viewAll, panel).Top > In(Named<Border>(panel, "StatsTopCard"), panel).Bottom);
    }

    [AvaloniaFact]
    public void TopPlayed_RightToLeft_MirrorsTheColumns()
    {
        var (_, _, panel) = Open(1000, SettingsViewModel.SubStatisticsTop, rtl: true);
        var columns = Named<Grid>(panel, "StatsTopColumns").Children.OfType<StackPanel>().Select(c => In(c, _window!)).ToList();
        // Artists first from the right (where the window shows them).
        Assert.True(columns[0].Left > columns[1].Right && columns[1].Left > columns[2].Right, string.Join(" ", columns));
        Assert.Empty(Overflow(panel));
    }

    [AvaloniaFact]
    public void TopPlayed_Narrow_OneListUnderTheOther()
    {
        var (_, _, panel) = Open(732, SettingsViewModel.SubStatisticsTop, longNames: true);
        var columns = Named<Grid>(panel, "StatsTopColumns").Children.OfType<StackPanel>().Select(c => In(c, panel)).ToList();
        _o.WriteLine($"tab {panel.Bounds.Width:0} wide; lists {string.Join(" ", columns)}");
        Assert.True(columns[1].Top >= columns[0].Bottom + 17 && columns[2].Top >= columns[1].Bottom + 17);
        Assert.Equal(columns[0].Width, columns[1].Width, 1);
        Assert.Empty(Overflow(panel));
    }

    [AvaloniaFact]
    public void Library_TwoRowsOfFour_OverTheQualityBar_AndFormatChips()
    {
        var (view, vm, panel) = Open(1000, SettingsViewModel.SubStatisticsLibrary);
        var figures = Named<UniformGrid>(panel, "StatsLibraryFigures");
        var facts = Named<UniformGrid>(panel, "StatsLibraryFacts");
        Assert.Equal(4, figures.Columns);
        var big = figures.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("stats-fig")).ToList();
        var small = facts.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("stats-fig")).ToList();
        Assert.Equal(new[] { "3", "2", "3", "0" }, big.Select(t => t.Text));
        Assert.Equal(new[] { "9 min", "3:00", "20-bit", "61.4 kHz" }, small.Select(t => t.Text));
        Assert.All(big, t => Assert.Equal(27, t.FontSize));
        Assert.All(small, t => Assert.Equal(19, t.FontSize));
        Assert.Single(big.Select(t => In(t, panel).Top).Distinct());
        Assert.True(In(facts, panel).Top > In(figures, panel).Bottom);

        // The shared block shows only its quality bar here (the page keeps its six figures).
        var block = Named<StatsLibraryPanel>(panel, "StatsLibraryBlock");
        Assert.False(block.GetVisualDescendants().OfType<UniformGrid>().Single(g => g.Classes.Contains("lib-figures")).IsVisible);
        var bar = block.GetVisualDescendants().OfType<Border>().First(b => b.Name == "QualityBar");
        Assert.True(bar.IsEffectivelyVisible);
        Assert.True(In(bar, panel).Top > In(facts, panel).Bottom);
        Assert.InRange(In(bar, panel).Top - In(facts, panel).Bottom, 20, 70);

        var chips = Named<ItemsControl>(panel, "StatsFormatChips").GetVisualDescendants().OfType<Button>().ToList();
        Assert.Equal(new[] { "FLAC 2", "MP3 1" },
            chips.Select(c => string.Join(" ", c.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text))));
        // A chip lists its songs, as the page's row does (GitHub #281).
        (FormatSongsScope Scope, int Count)? opened = null;
        vm.OpenFormatSongsRequested += (_, e) => opened = e;
        chips[1].Command!.Execute(chips[1].CommandParameter);
        Assert.Equal((FormatSongsScope.ForFormat("MP3"), 1), opened);
    }

    [AvaloniaFact]
    public void History_RowsNewestFirst_ClearHistoryUnderTheCardAtTheRight()
    {
        var (_, vm, panel) = Open(1000, SettingsViewModel.SubStatisticsHistory);
        var rows = panel.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("stats-row") && b.IsEffectivelyVisible).ToList();
        Assert.Equal(11, rows.Count);
        Assert.All(rows, r => Assert.Equal(46, r.Bounds.Height, 1));
        Assert.Equal("Two", rows[0].GetVisualDescendants().OfType<TextBlock>().First().Text);
        // macOS writes the time with a narrow no-break space before PM.
        Assert.Equal("7:40 PM", rows[0].GetVisualDescendants().OfType<TextBlock>().Last().Text?.Replace('\u202F', ' '));
        var clear = Named<Button>(panel, "StatsClearHistoryButton");
        Assert.True(clear.IsEffectivelyVisible);
        Assert.InRange(In(panel, panel).Right - In(clear, panel).Right, -0.5, 0.5);
        Assert.True(In(clear, panel).Top > In(Named<Border>(panel, "StatsHistoryCard"), panel).Bottom);
    }

    // The smallest window (780: the sheet is 732 wide) and 125 %: display scaling, and Interface Size
    // (the layout itself 1.25 times narrower). Every sub-tab, nothing past the tab's edge.
    [AvaloniaTheory]
    [InlineData(1000, 1.0, 1.0)]
    [InlineData(1000, 1.25, 1.0)]
    [InlineData(732, 1.0, 1.0)]
    [InlineData(732, 1.25, 1.0)]
    [InlineData(732, 1.0, 1.25)]
    public void EverySubTab_FitsItsWidth(double width, double renderScale, double uiScale)
    {
        foreach (var sub in new[] { SettingsViewModel.SubStatisticsOverview, SettingsViewModel.SubStatisticsTop,
                     SettingsViewModel.SubStatisticsLibrary, SettingsViewModel.SubStatisticsHistory })
        {
            var (_, _, panel) = Open(width, sub, renderScale: renderScale, uiScale: uiScale, longNames: true);
            var over = Overflow(panel);
            Assert.True(over.Count == 0, $"{sub} at {width} x{renderScale} ui {uiScale} (tab {panel.Bounds.Width:0}): " + string.Join(", ", over));
            _window!.Close();
            _window = null;
        }
    }

    [AvaloniaFact]
    public void Search_FindsTheStatisticsCards_AndEnterOpensTheirSubTab()
    {
        var (view, vm, panel) = Open(1000, SettingsViewModel.SubStatisticsOverview);
        vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
        Pump(50);
        view.SettingsSearchBox.Text = "bit depth";
        Pump(50);
        Assert.Equal(SettingsViewModel.TabStatistics, vm.SelectedSettingsTab);
        Assert.Equal(1, vm.Sections.Single(s => s.Key == SettingsViewModel.TabStatistics).MatchCount);
        Assert.True(Named<Border>(panel, "StatsLibraryCard").IsEffectivelyVisible);
        view.SettingsSearchBox.Focus();
        _window!.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump(50);
        Assert.Equal(SettingsViewModel.SubStatisticsLibrary, vm.SelectedSubTab(SettingsViewModel.TabStatistics));
        view.SettingsSearchBox.Text = "";
        Pump(50);
        Assert.True(Named<Border>(panel, "StatsFormatsCard").IsEffectivelyVisible);
        Assert.False(Named<Border>(panel, "StatsListeningCard").IsEffectivelyVisible);

        // Each sub-tab's words find its card.
        foreach (var (query, card) in new[] { ("days with music", "StatsListeningCard"), ("plays by hour", "StatsHoursCard"),
                     ("songs", "StatsTopCard"), ("formats", "StatsFormatsCard"), ("clear history", "StatsHistoryCard") })
        {
            view.SettingsSearchBox.Text = query;
            Pump(50);
            Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabStatistics).MatchCount >= 1, query);
            Assert.True(Named<Border>(panel, card).IsEffectivelyVisible, query);
        }
        view.SettingsSearchBox.Text = "";
        Pump(50);
    }

    // ── Pictures (NOCTIS_TEST_SKIA=1, NOCTIS_STATSB_SHOTS=<folder>) ──

    [AvaloniaFact]
    public void Shots()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_STATSB_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var host = Application.Current!;
        var oldVariant = host.RequestedThemeVariant;
        var app = new Noctis.App { ThemeHost = host };
        try
        {
            app.SetAccent("#E84A5A");
            // Persian as the app shows it (Persian words, the layout as it is), and Arabic with the
            // whole window mirrored (what a right-to-left layout would give).
            foreach (var (theme, tag, culture, rtl, width) in new[]
                     {
                         (Noctis.App.ThemeGray, "dark", "en", false, 1000.0),
                         (Noctis.App.ThemeLight, "light", "en", false, 732.0),
                         (Noctis.App.ThemeGray, "fa", "fa", false, 1000.0),
                         (Noctis.App.ThemeGray, "ar-rtl", "ar", true, 1000.0),
                     })
            {
                app.SetTheme(theme);
                foreach (var sub in new[] { SettingsViewModel.SubStatisticsOverview, SettingsViewModel.SubStatisticsTop,
                             SettingsViewModel.SubStatisticsLibrary, SettingsViewModel.SubStatisticsHistory })
                {
                    Open(width, sub, height: 780, culture: culture, rtlWindow: rtl);
                    Pump(600);
                    var path = Path.Combine(dir, $"{tag}-{sub}.png");
                    _window!.CaptureRenderedFrame()!.Save(path);
                    _o.WriteLine(path);
                    _window.Close();
                    _window = null;
                }
            }
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            foreach (var layer in host.Resources.MergedDictionaries.OfType<Noctis.Helpers.ResourceLayer>().ToList())
                host.Resources.MergedDictionaries.Remove(layer);
            host.RequestedThemeVariant = oldVariant;
        }
    }
}
