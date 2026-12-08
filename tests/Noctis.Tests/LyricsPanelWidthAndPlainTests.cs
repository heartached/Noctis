using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-08, the panel view itself: its lines follow the dragged width (re-wrapped, the sung
/// line kept at its anchor, no jump to the top, no glide left aimed at the old layout), and the
/// plain background (theme drawer colour, the artwork / colour stack and the flowing animator off,
/// so nothing behind the lyrics draws per frame).
/// </summary>
public class LyricsPanelWidthAndPlainTests
{
    private sealed class StubLrcLib : ILrcLibService
    {
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
        public Task<List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default)
            => Task.FromResult(new List<LrcLibResult>());
    }

    private sealed class StubNetEase : INetEaseService
    {
        public Task<LrcLibResult?> SearchLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
    }

    private sealed class StubMetadata : IMetadataService
    {
        public Track? ReadTrackMetadata(string filePath) => null;
        public Track? ReadTrackMetadata(string filePath, out byte[]? embeddedArt) { embeddedArt = null; return null; }
        public byte[]? ExtractAlbumArt(string filePath) => null;
        public bool WriteTrackMetadata(Track track) => false;
        public bool WriteTrackMetadata(Track track, string targetFilePath, string? titleOverride = null) => false;
        public bool WriteAlbumArt(string filePath, byte[]? imageData) => false;
        public bool WriteRating(string filePath, int rating, bool isDisliked) => false;
        bool IMetadataService.WriteAdvancedFields(string filePath, AdvancedTagIO.AdvancedFields fields,
            AdvancedTagIO.AdvancedFields original) => false;
        public AudioFileInfo? ReadFileInfo(string filePath) => null;
    }

    private static LyricsViewModel MakeViewModel()
    {
        var player = new PlayerViewModel(
            new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        return new LyricsViewModel(
            player, new StubLrcLib(), new StubNetEase(), new StubMetadata(),
            new TestPersistenceService(), new FakeLibraryService());
    }

    private static async Task Pump(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(8);
        }
    }

    private static List<LyricLine> MakeLines(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new LyricLine
            {
                Timestamp = TimeSpan.FromSeconds(i * 3),
                Text = i % 2 == 0
                    ? $"Line {i}: a longer lyric that wraps onto two or three lines in a narrow panel"
                    : $"Line {i} short",
            })
            .ToList();

    private static Panel LinesPanel(LyricsPanelView view)
    {
        var items = view.FindControl<ItemsControl>("PanelItemsControl")!;
        var presenter = items.GetVisualDescendants().OfType<ItemsPresenter>().First();
        return (Panel)presenter.GetVisualChildren().First();
    }

    /// <summary>Where the sung line sits against where the panel anchors it (the view's own
    /// ComputeTargetOffset math), in px; and the scroll offset.</summary>
    private static (double Off, double Offset) AnchorError(LyricsPanelView view, int index)
    {
        var sv = view.FindControl<ScrollViewer>("PanelScrollViewer")!;
        var panel = LinesPanel(view);
        var child = panel.Children[index];
        var top = child.TransformToVisual(panel)!.Value.Transform(default).Y;
        var target = LyricsScrollAnchor.ComputeAnchorOffset(top, child.Bounds.Height, sv.Viewport.Height, sv.Extent.Height);
        return (Math.Abs(sv.Offset.Y - target), sv.Offset.Y);
    }

    private static bool AnyLineDisplaced(LyricsPanelView view) =>
        LinesPanel(view).Children.Any(c => c.RenderTransform is TranslateTransform { Y: var y } && Math.Abs(y) > 0.01);

    [AvaloniaFact]
    public async Task Width_LinesRewrap_AndTheSungLineStaysAnchored_WhileAndAfterResizing()
    {
        var vm = MakeViewModel();
        vm.LyricLines.ReplaceAll(MakeLines(40));
        var view = new LyricsPanelView { DataContext = vm };
        var win = new Window { Width = 340, Height = 700, Content = view };
        win.Show();
        view.FollowPanelWidth();
        await Pump(120);
        try
        {
            Assert.Equal(292, view.LineColumnWidth); // the stock column, as the XAML had it

            vm.ActiveLineIndex = 20;
            await Pump(1500);
            var (before, offsetBefore) = AnchorError(view, 20);
            Assert.True(before < 1.5, $"not anchored before the drag: {before:F1}px");
            Assert.True(offsetBefore > 200);
            var tallBefore = LinesPanel(view).Children[20].Bounds.Height;

            // Wider: fewer wrapped rows, so every line above moves up; the list must follow.
            foreach (var w in new[] { 380.0, 430, 480, 540, 600 })
            {
                win.Width = w;
                await Pump(40);
            }
            await Pump(200);
            Assert.Equal(600 - 48, view.LineColumnWidth);
            Assert.True(LinesPanel(view).Children[20].Bounds.Height < tallBefore, "the long line did not re-wrap");
            var (wide, offsetWide) = AnchorError(view, 20);
            Assert.True(wide < 1.5, $"sung line off its anchor after widening: {wide:F1}px");
            Assert.True(offsetWide > 100, "the list jumped to the top");

            // A line change mid-drag: the glide is dropped for the new layout, nothing left displaced.
            vm.ActiveLineIndex = 22;
            await Pump(30);
            win.Width = 300;
            await Pump(1500);
            Assert.Equal(300 - 48, view.LineColumnWidth);
            var (narrow, _) = AnchorError(view, 22);
            Assert.True(narrow < 1.5, $"sung line off its anchor after a mid-glide resize: {narrow:F1}px");
            Assert.False(AnyLineDisplaced(view), "a cascade translate was left on a line");

            // And it still follows the song afterwards.
            vm.ActiveLineIndex = 26;
            await Pump(1500);
            Assert.True(AnchorError(view, 26).Off < 1.5);
        }
        finally
        {
            win.Close();
        }
    }

    [AvaloniaFact]
    public async Task Width_NotFollowed_KeepsTheStockColumn_ForTheStudioPreview()
    {
        var vm = MakeViewModel();
        vm.LyricLines.ReplaceAll(MakeLines(10));
        var view = new LyricsPanelView { DataContext = vm };
        var win = new Window { Width = 600, Height = 600, Content = view };
        win.Show();
        await Pump(80);
        Assert.Equal(292, view.LineColumnWidth);
        win.Close();
    }

    private static object? PrivateField(object o, string name) =>
        o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(o);

    [AvaloniaTheory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public async Task Plain_ThemeSurface_NoArtworkStack_NoFlow_AndBack(string theme)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = MakeViewModel();
        vm.LyricLines.ReplaceAll(MakeLines(10));
        var view = new LyricsPanelView { DataContext = vm };
        var win = new Window
        {
            Width = 360, Height = 720, Content = view,
            RequestedThemeVariant = theme == "Light" ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        win.Show();
        vm.IsColorModeArtwork = true;
        vm.Player.LyricsFlowingLightEnabled = true; // the most the panel ever animates
        await Pump(80);
        var flow = (FlowingArtworkAnimator)PrivateField(view, "_flow")!;
        Assert.True(flow.IsRunning);
        var rich = view.FindControl<Panel>("PanelRichBackground")!;
        var plain = view.FindControl<Border>("PanelPlainBackground")!;
        Assert.True(rich.IsVisible);
        Assert.False(plain.IsVisible);
        Assert.Same(vm.LyricsPrimaryFg, view.LinePrimaryFg);

        view.SetPlainBackground(true);
        await Pump(400);
        Assert.False(rich.IsEffectivelyVisible);
        Assert.True(plain.IsEffectivelyVisible);
        // Nothing behind the lyrics runs: no frame loop, no visibility or play poll.
        Assert.False(flow.Enabled);
        Assert.False(flow.IsRunning);
        Assert.Null(PrivateField(flow, "_visibilityPoll"));
        Assert.Null(PrivateField(flow, "_playPoll"));
        // The theme's drawer pair: opaque fill, its own text colour on the lines.
        Assert.True(view.TryFindResource(LyricsPanelView.PlainBackgroundKey, view.ActualThemeVariant, out var bg));
        Assert.True(view.TryFindResource(LyricsPanelView.PlainForegroundKey, view.ActualThemeVariant, out var fg));
        Assert.Equal(((ISolidColorBrush)bg!).Color, ((ISolidColorBrush)plain.Background!).Color);
        Assert.Equal(255, ((ISolidColorBrush)plain.Background!).Color.A);
        Assert.Equal(((ISolidColorBrush)fg!).Color, ((ISolidColorBrush)view.LinePrimaryFg!).Color);
        // The lines draw with it (the template's binding).
        var line = view.GetVisualDescendants().OfType<LyricTextBlock>().First(t => t.IsEffectivelyVisible);
        Assert.Equal(((ISolidColorBrush)fg).Color, ((ISolidColorBrush)line.Foreground!).Color);
        // A colour the page picks later does not leak into the plain panel.
        vm.LyricsPrimaryFg = Brushes.Black;
        Assert.Equal(((ISolidColorBrush)fg).Color, ((ISolidColorBrush)view.LinePrimaryFg!).Color);

        view.SetPlainBackground(false);
        await Pump(120);
        Assert.True(rich.IsVisible);
        Assert.False(plain.IsVisible);
        Assert.Same(vm.LyricsPrimaryFg, view.LinePrimaryFg);
        Assert.True(flow.IsRunning);
        win.Close();
    }

    /// <summary>Default path: no plain background unless asked (Settings off), the page's look.</summary>
    [AvaloniaFact]
    public void Plain_IsOffByDefault()
    {
        Assert.False(new AppSettings().LyricsPanelPlainBackground);
        var view = new LyricsPanelView { DataContext = MakeViewModel() };
        Assert.False(view.IsPlainBackground);
        Assert.True(view.FindControl<Panel>("PanelRichBackground")!.IsVisible);
        Assert.False(view.FindControl<Border>("PanelPlainBackground")!.IsVisible);
    }
}
