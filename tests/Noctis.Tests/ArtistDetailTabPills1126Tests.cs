using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-26: the artist page tabs are rounded pills in the "See all" family instead of
/// labels over an accent underline and a hairline. Selected = the solid accent pill See all
/// is. Owner 12-06: the tabs are connected, all inside one chip-coloured bubble; the rest are
/// plain text on it.
/// </summary>
public class ArtistDetailTabPills1126Tests
{
    private readonly ITestOutputHelper _o;
    public ArtistDetailTabPills1126Tests(ITestOutputHelper o) => _o = o;

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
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

    private static Album MakeAlbum(string name, string artist, int year, int trackCount)
    {
        var id = Guid.NewGuid();
        var album = new Album { Id = id, Name = name, Artist = artist, Year = year, Tracks = new List<Track>() };
        for (var i = 1; i <= trackCount; i++)
        {
            album.Tracks.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"{name} {i}", Artist = artist, AlbumArtist = artist, Album = name,
                AlbumId = id, TrackNumber = i, DiscNumber = 1, Year = year, Duration = TimeSpan.FromMinutes(3),
                PlayCount = trackCount - i, Genre = "Alternative",
            });
        }
        album.TrackCount = trackCount;
        return album;
    }

    private static (ArtistDetailView View, Window Win, ArtistDetailViewModel Vm) Mount()
    {
        var lib = new FakeLibraryService();
        ((List<Album>)lib.Albums).AddRange(new[]
        {
            MakeAlbum("Phases", "Chase Atlantic", 2019, 12),
            MakeAlbum("Beauty in Death", "Chase Atlantic", 2021, 10),
            MakeAlbum("Swim", "Chase Atlantic", 2022, 1),
        });
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("Chase Atlantic", lib, player);
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window
        {
            Width = 1280, Height = 900, Content = view,
            RequestedThemeVariant = ThemeVariant.Dark,
            Background = new SolidColorBrush(Color.Parse("#141414")),
        };
        win.Show();
        Pump(400);
        return (view, win, vm);
    }

    private static List<Button> Tabs(Control view) => view.GetVisualDescendants().OfType<Button>()
        .Where(b => b.Classes.Contains("page-tab") && b.IsVisible).ToList();

    private static Color Fill(Button b) =>
        AccentTestHarness.ColorOf(b.GetVisualDescendants().OfType<ContentPresenter>().First().Background);

    [AvaloniaFact]
    public void Tabs_ArePills_SelectedIsTheTextColour()
    {
        EnsureAppStyles();
        AccentTestHarness.WithAccent("#E74856", ThemeVariant.Dark, () =>
        {
            var (view, win, vm) = Mount();
            try
            {
                var tabs = Tabs(view);
                Assert.Equal(5, tabs.Count);
                // Owner 12-17, design A: the selected tab is filled in the text colour, its label in
                // the page's; no "See all" pills on the Overview, the titles open the tabs.
                Assert.DoesNotContain(view.FindControl<StackPanel>("OverviewPanel")!.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("see-all-pill"));
                Assert.True(view.TryFindResource("SystemControlForegroundBaseHighBrush", view.ActualThemeVariant, out var inkRes));
                var ink = AccentTestHarness.ColorOf(inkRes as IBrush);

                // No underline and no hairline under the strip any more.
                Assert.DoesNotContain(view.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("tab-underline"));
                // One bubble holds every tab; beside it on the row only the Video | Picture switch
                // (owner 12-17), which shows only with an artist video.
                var strip = tabs[0].GetVisualParent<Noctis.Controls.SlidingPillStrip>()!;
                var bubble = strip.GetVisualParent<Border>()!;
                Assert.Contains("tab-bubble", bubble.Classes);
                Assert.All(tabs, t => Assert.Same(strip, t.GetVisualParent()));
                var outer = bubble.GetVisualParent<Noctis.Controls.CentreEndPanel>()!;
                Assert.Equal(2, outer.Children.Count);
                Assert.False(outer.Children[1].IsVisible);
                Assert.Equal(new CornerRadius(999), bubble.CornerRadius);
                // It hugs its tabs: no wider than them plus its own padding.
                Assert.Equal(strip.Bounds.Width + bubble.Padding.Left + bubble.Padding.Right, bubble.Bounds.Width, 0.5);

                var selected = Assert.Single(tabs, t => t.Classes.Contains("selected"));
                Assert.Equal("Overview", Avalonia.Automation.AutomationProperties.GetName(selected));
                // The fill is the strip's pill, under the selected tab; the tab paints none itself.
                Assert.Equal(ink, AccentTestHarness.ColorOf(strip.IndicatorBrush));
                Assert.Equal(selected.Bounds, strip.IndicatorRect);
                Assert.Equal(0, Fill(selected).A);
                Assert.NotEqual(ink, AccentTestHarness.ColorOf(selected.Foreground));

                Assert.True(view.TryFindResource("ChipBackground", view.ActualThemeVariant, out var chipRes));
                var chip = AccentTestHarness.ColorOf(chipRes as IBrush);
                Assert.Equal(chip, AccentTestHarness.ColorOf(bubble.Background));
                foreach (var tab in tabs.Where(t => t != selected))
                {
                    Assert.DoesNotContain("selected", tab.Classes);
                    Assert.Equal(0, Fill(tab).A); // plain text on the bubble
                    Assert.Equal(selected.Bounds.Height, tab.Bounds.Height, 0.5);
                }
                Assert.True(strip.Spacing is > 0 and < 12, $"gap {strip.Spacing}");

                // Under the pointer a plain tab lights up on the bubble, at once (a glided fill
                // never arrived: it stayed at its start colour while the pointer was over the tab).
                Assert.True(view.TryFindResource("ChipHoverBackground", view.ActualThemeVariant, out var hoverRes));
                var albums = tabs.Single(t => Avalonia.Automation.AutomationProperties.GetName(t) == "Albums");
                win.MouseMove(albums.TranslatePoint(new Point(albums.Bounds.Width / 2, albums.Bounds.Height / 2), win)!.Value);
                Pump(400);
                Assert.True(albums.IsPointerOver);
                Assert.Equal(AccentTestHarness.ColorOf(hoverRes as IBrush), Fill(albums));
                // Clicked with the pointer still on it: the selected pill.
                var at = albums.TranslatePoint(new Point(albums.Bounds.Width / 2, albums.Bounds.Height / 2), win)!.Value;
                win.MouseDown(at, Avalonia.Input.MouseButton.Left);
                win.MouseUp(at, Avalonia.Input.MouseButton.Left);
                Pump(400);
                Assert.Contains("selected", albums.Classes);
                Assert.Equal(albums.Bounds, strip.IndicatorRect);
                Assert.Equal(0, Fill(albums).A);
                win.MouseMove(new Point(2, 2));
                Pump(400);
                Assert.Equal(albums.Bounds, strip.IndicatorRect);
                // Back to Overview for the rest of the test.
                selected.Command!.Execute(selected.CommandParameter);
                Pump(400);
                Assert.Equal(0, Fill(albums).A);

                // Picking a tab moves the pill (a 220 ms slide, the colours crossing over meanwhile).
                var songs = tabs.Single(t => Avalonia.Automation.AutomationProperties.GetName(t) == "Songs");
                songs.Command!.Execute(songs.CommandParameter);
                Pump(400);
                Assert.Contains("selected", songs.Classes);
                Assert.DoesNotContain("selected", selected.Classes);
                Assert.Equal(songs.Bounds, strip.IndicatorRect);
                Assert.Equal(0, Fill(selected).A);
                Assert.True(vm.IsTabSongs);
            }
            finally { win.Close(); }
        });
    }

    /// <summary>Picture of the strip next to a See all pill (real rendering only):
    /// NOCTIS_TEST_SKIA=1 and NOCTIS_TAB_SHOTS_DIR set.</summary>
    [AvaloniaFact]
    public void TabStrip_SavePng()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_TAB_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        EnsureAppStyles();

        foreach (var (accent, name) in new[] { ("#E74856", "red"), ("#F2F2F2", "white") })
        {
            AccentTestHarness.WithAccent(accent, ThemeVariant.Dark, () =>
            {
                var (view, win, _) = Mount();
                try
                {
                    var tabs = Tabs(view);
                    var seeAll = view.GetVisualDescendants().OfType<Button>()
                        .First(b => b.Classes.Contains("section-link") && b.IsEffectivelyVisible);
                    var top = tabs[0].TranslatePoint(new Point(0, 0), win)!.Value;
                    var sa = seeAll.TranslatePoint(new Point(0, 0), win)!.Value;
                    var full = Path.Combine(dir, $"_tabs-{name}-full.png");
                    win.CaptureRenderedFrame()!.Save(full);
                    Crop(full, Path.Combine(dir, $"tabs-{name}.png"), new SKRectI(0, (int)top.Y - 150, (int)win.Width,
                        (int)(Math.Max(sa.Y + seeAll.Bounds.Height, top.Y + tabs[0].Bounds.Height)) + 60));
                    File.Delete(full);
                    _o.WriteLine(Path.Combine(dir, $"tabs-{name}.png"));
                }
                finally { win.Close(); }
            });
        }
    }

    private static void Crop(string src, string dst, SKRectI rect)
    {
        using var bmp = SKBitmap.Decode(src);
        rect = SKRectI.Intersect(rect, new SKRectI(0, 0, bmp.Width, bmp.Height));
        using var sub = new SKBitmap(rect.Width, rect.Height);
        bmp.ExtractSubset(sub, rect);
        using var img = SKImage.FromBitmap(sub);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(dst);
        data.SaveTo(fs);
    }
}
