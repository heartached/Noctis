using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Controls.Presenters;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.ViewModels;
using Noctis.Views;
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
    // ── 8. A Persian word with a ZWNJ inside left-to-right text kept its halves in order ──

    /// <summary>The helper: a right-to-left stretch with a joiner is isolated once (twice changes
    /// nothing), its marks stay with it, text without a joiner is the same string.</summary>
    [Fact]
    public void IsolateJoinedRightToLeft_WrapsOnlyJoinedStretches_Once()
    {
        const string plain = "Love تو and you";
        Assert.Same(plain, TextDirection.IsolateJoinedRightToLeft(plain));
        Assert.Null(TextDirection.IsolateJoinedRightToLeft(null));

        var once = TextDirection.IsolateJoinedRightToLeft("I want می\u200Cخواهم تو tonight")!;
        Assert.Equal("I want \u2067می\u200Cخواهم تو\u2069 tonight", once);
        Assert.Same(once, TextDirection.IsolateJoinedRightToLeft(once));

        // Harakat on the last letter stay inside; a second stretch after Latin is its own.
        Assert.Equal("a \u2067خانه\u200Cهاَ\u2069 b \u2067مر\u200Cحبا\u2069",
            TextDirection.IsolateJoinedRightToLeft("a خانه\u200Cهاَ b مر\u200Cحبا"));
        // A line break ends a stretch.
        Assert.Equal("x \u2067می\u200Cخواهم\u2069\nتو y", TextDirection.IsolateJoinedRightToLeft("x می\u200Cخواهم\nتو y"));
    }

    /// <summary>Real Skia (NOCTIS_TEST_SKIA=1): a title, an artist line and an English lyric line
    /// (its direction set by its own binding, LyricTextBlock) holding a Persian word with a ZWNJ
    /// read left to right, and the Persian stretch's letters sit where a single right-to-left
    /// TextLayout of that stretch puts them (before: "می" and "خواهم" swapped places).</summary>
    [AvaloniaTheory]
    [InlineData("Love می\u200Cخواهم", "می\u200Cخواهم")]
    [InlineData("I want می\u200Cخواهم تو tonight", "می\u200Cخواهم تو")]
    [InlineData("Ghost (خانه\u200Cها) feat. Sia", "خانه\u200Cها")]
    public void JoinedPersianWord_KeepsItsOrder_InLeftToRightText(string text, string phrase)
    {
        if (!HeadlessTestApp.RealRendering) return; // needs real shaping
        var title = new TextBlock { Text = text, FontSize = 20 };
        AutoTextDirection.SetIsEnabled(title, true);
        var lyric = new LyricTextBlock { Text = text, FontSize = 20, FlowDirection = FlowDirection.LeftToRight, TextWrapping = TextWrapping.Wrap };
        AutoTextDirection.SetIsEnabled(lyric, true);
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(title);
        panel.Children.Add(lyric);
        var win = new Window { Width = 700, Height = 200, Content = panel };
        win.Show();
        try
        {
            ArtistAboutSheetTests.Pump(4);
            using var reference = new TextLayout(phrase, title.FontFamily is { } f ? new Typeface(f) : Typeface.Default, 20, Brushes.White,
                flowDirection: FlowDirection.RightToLeft);
            foreach (var block in new TextBlock[] { title, lyric })
            {
                Assert.Equal(FlowDirection.LeftToRight, block.FlowDirection);
                var shown = block.Text!;
                Assert.Equal(text, shown.Replace("\u2067", "").Replace("\u2069", ""));
                var at = shown.IndexOf(phrase, StringComparison.Ordinal);
                Assert.True(at >= 0, shown);
                var layout = block.TextLayout;
                double? blockOrigin = null, refOrigin = null;
                for (var k = 0; k < phrase.Length; k++)
                {
                    if (!char.IsLetter(phrase[k])) continue;
                    var x = layout.HitTestTextPosition(at + k).X;
                    var r = reference.HitTestTextPosition(k).X;
                    blockOrigin ??= x;
                    refOrigin ??= r;
                    Assert.True(Math.Abs((x - blockOrigin.Value) - (r - refOrigin.Value)) < 0.6,
                        $"{block.GetType().Name} '{text}': letter {k} at {x - blockOrigin:F1}, a right-to-left layout of '{phrase}' puts it at {r - refOrigin:F1}");
                }
                // The Latin start stays on the left of the stretch.
                Assert.True(layout.HitTestTextPosition(0).X < layout.HitTestTextPosition(at).X);
            }
        }
        finally
        {
            win.Close();
        }
    }
    // ── 9. Tab hover fills that do not wait on a transition ──

    /// <summary>The Settings rail's hover fill is the style's value the moment the row is hovered:
    /// nothing glides it from a stale start (a BrushTransition on it, started by the pointer, does
    /// not finish headless and would leave the start colour here), and the row's presenter has no
    /// Background transition at all. The artist page's tabs are checked with a real pointer by
    /// ArtistDetailTabPills1126Tests.</summary>
    [AvaloniaFact]
    public void SettingsRail_HoverFill_IsTheStylesAtOnce()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new ContentPackThemeTests.NoOpHistory());
        var view = new SettingsView { DataContext = vm };
        var win = new Window { Width = 1100, Height = 760, Content = view };
        win.Show();
        try
        {
            ArtistAboutSheetTests.Pump(4);
            var rows = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("rail-item") && !b.Classes.Contains("active") && b.IsEffectivelyVisible).ToList();
            Assert.True(rows.Count > 5, $"{rows.Count} rail rows");
            Assert.True(view.TryFindResource("SystemControlBackgroundListMediumBrush", view.ActualThemeVariant, out var hover));
            foreach (var row in rows.Take(4))
            {
                var presenter = row.GetVisualDescendants().OfType<ContentPresenter>().First();
                Assert.DoesNotContain(presenter.Transitions ?? new Avalonia.Animation.Transitions(),
                    t => t is Avalonia.Animation.BrushTransition { Property.Name: "Background" });
                Assert.Equal(0, AccentTestHarness.ColorOf(presenter.Background).A);
                ((Avalonia.Controls.IPseudoClasses)row.Classes).Set(":pointerover", true);
                ArtistAboutSheetTests.Pump(2);
                Assert.Equal(AccentTestHarness.ColorOf(hover as IBrush), AccentTestHarness.ColorOf(presenter.Background));
                ((Avalonia.Controls.IPseudoClasses)row.Classes).Set(":pointerover", false);
                ArtistAboutSheetTests.Pump(2);
                Assert.Equal(0, AccentTestHarness.ColorOf(presenter.Background).A);
            }
        }
        finally
        {
            win.Close();
        }
    }
    // ── 10. Lyrics page overlay buttons clear the cover and the title in a 960 x 560 window ──

    /// <summary>960 x 560 at 100 % Interface Size (the wide layout) and 125 % (768 x 448 for the page:
    /// the narrow one), with and without a music video, with the no-lyrics pills and with the
    /// Follow pill: no overlay button (the Audio / Video switch, Wrong video?, Save this video,
    /// Follow, Search Lyrics / Add Lyrics) overlaps the cover or the title, artist or album line.</summary>
    [AvaloniaTheory]
    [InlineData(1.0, false, false)]
    [InlineData(1.0, true, false)]
    [InlineData(1.0, true, true)]
    [InlineData(1.25, false, false)]
    [InlineData(1.25, true, false)]
    [InlineData(1.25, true, true)]
    public void LyricsPage_OverlayButtons_ClearTheCoverAndTitle(double interfaceSize, bool video, bool follow)
    {
        var (win, view, player) = MusicVideoChromeTests.Mount(960, 560, interfaceSize);
        try
        {
            if (video) MusicVideoChromeTests.Stream(view, player);
            if (follow) ((LyricsViewModel)view.DataContext!).IsAutoFollowPaused = true;
            MusicVideoChromeTests.Pump();
            var narrow = view.Bounds.Width < 900;
            Assert.Equal(interfaceSize > 1, narrow);

            Rect InView(Control c) => new(c.TranslatePoint(default, view)!.Value, c.Bounds.Size);
            bool Shown(Control? c) => c is { IsEffectivelyVisible: true, Bounds.Width: > 0, Bounds.Height: > 0 };
            var header = new[] { "AlbumArtBorder", "TitleMarquee", "ArtistMarquee", "AlbumMarquee" }
                .Select(n => view.FindControl<Control>(n)).Where(Shown).Select(c => (Name: c!.Name!, Rect: InView(c))).ToList();
            Assert.Contains(header, h => h.Name == "AlbumArtBorder");
            Assert.Contains(header, h => h.Name == "TitleMarquee");

            var overlays = new List<(string Name, Rect Rect)>();
            foreach (var n in new[] { "MusicVideoSwitch", "WrongMusicVideoButton", "SaveMusicVideoButton", "FollowButton" })
                if (view.FindControl<Control>(n) is { } c && Shown(c)) overlays.Add((n, InView(c)));
            var right = view.FindControl<Control>("RightPanel")!;
            foreach (var b in right.GetVisualDescendants().OfType<Button>().Where(b => Shown(b) && b.Classes.Contains("pill-btn") && b.Name != "FollowButton"))
                overlays.Add((b.Name ?? Avalonia.Automation.AutomationProperties.GetName(b) ?? "pill", InView(b)));
            if (video)
            {
                Assert.Contains(overlays, o => o.Name == "MusicVideoSwitch");
                Assert.Contains(overlays, o => o.Name == "WrongMusicVideoButton");
            }
            if (follow) Assert.Contains(overlays, o => o.Name == "FollowButton");
            Assert.NotEmpty(overlays);

            var log = new System.Text.StringBuilder($"lyrics 960x560 @{interfaceSize:P0} video={video} follow={follow} page {view.Bounds.Size} narrow={narrow}\n");
            foreach (var (n, r) in header) log.AppendLine($"  header {n} {r}");
            foreach (var (n, r) in overlays) log.AppendLine($"  overlay {n} {r}");
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13c_measure.txt"), log.ToString());

            foreach (var (on, or) in overlays)
            foreach (var (hn, hr) in header)
            {
                var overlap = or.Intersect(hr);
                Assert.True(overlap.Width <= 0.5 || overlap.Height <= 0.5,
                    $"@{interfaceSize:P0} video={video} narrow={narrow}: {on} {or} overlaps {hn} {hr} by {overlap.Width:F1} x {overlap.Height:F1}");
            }
        }
        finally
        {
            win.Close();
        }
    }
}
