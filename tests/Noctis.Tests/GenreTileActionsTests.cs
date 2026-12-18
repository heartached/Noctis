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
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17: the genre wall's Play and Shuffle discs. Hovered, the disc vanished: its hover
/// fill (#303032 at 90 %) is the very lightness of the wall's darkest tiles (TileFill keeps a tile
/// at OkLab L 0.34 and deepens it to 0.26 towards the lower right, where the discs sit), so a
/// grey or dark purple tile showed the glyph alone (measured 1.03:1). The disc now deepens on
/// hover, which every tile colour shows. And the two discs are one size (no hover zoom: the
/// hovered Play stood 37.6 px against Shuffle's 36) with glyphs of one height, dead centre.
/// </summary>
public class GenreTileActionsTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"noctis-genreactions-{Guid.NewGuid():N}");

    public GenreTileActionsTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static void Pump(int n = 3)
    {
        for (var i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task PumpFor(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until) { Pump(1); await Task.Delay(5); }
    }

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 8000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition()) { Pump(1); await Task.Delay(5); }
        Pump();
    }

    private FakeLibraryService Library(IReadOnlyList<string> genres, SKColor? cover = null)
    {
        var lib = new FakeLibraryService();
        var n = 0;
        foreach (var genre in genres)
        {
            var artist = $"Artist {n}";
            var album = new Album
            {
                Id = Guid.NewGuid(), Name = $"{genre} Album", Artist = artist, Year = 2000 + n,
                ArtworkPath = ArtistOverviewShotsTests.Art(_dir, $"c{n}", cover ?? new SKColor(0x20, 0x20, 0x24), cover ?? new SKColor(0x30, 0x28, 0x40)),
            };
            for (var t = 0; t < 3; t++)
            {
                var track = new Track
                {
                    Id = Guid.NewGuid(), Title = $"{genre} {t}", Artist = artist, AlbumArtist = artist, Album = album.Name,
                    AlbumId = album.Id, Genre = genre, TrackNumber = t + 1, Duration = TimeSpan.FromMinutes(3),
                    FilePath = Path.Combine(_dir, $"{n}-{t}.flac"), AlbumArtworkPath = album.ArtworkPath,
                };
                album.Tracks.Add(track);
                lib.TrackList.Add(track);
            }
            album.TrackCount = album.Tracks.Count;
            ((List<Album>)lib.Albums).Add(album);
            lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = artist, AlbumCount = 1, TrackCount = 3 });
            n++;
        }
        return lib;
    }

    internal static double Luminance(Color c)
    {
        static double Lin(byte v) { var s = v / 255.0; return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    internal static double Contrast(Color a, Color b)
    {
        var la = Luminance(a); var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static Color Over(Color top, Color under)
    {
        var a = top.A / 255.0;
        byte Mix(byte t, byte u) => (byte)Math.Round(t * a + u * (1 - a));
        return Color.FromRgb(Mix(top.R, under.R), Mix(top.G, under.G), Mix(top.B, under.B));
    }

    private static Color Lerp(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    private sealed record Wall(GenresViewModel Vm, GenresView View, Window Window) : IDisposable
    {
        public Button Tile => View.GetVisualDescendants().OfType<Button>().First(x => x.Classes.Contains("genre-tile"));
        public List<Button> Actions => Tile.GetVisualDescendants().OfType<Button>().Where(x => x.Classes.Contains("genre-tile-action")).ToList();
        public void Dispose() { Window.Close(); Vm.Dispose(); Pump(); }
    }

    private async Task<Wall> Mount(SKColor? cover = null, FlowDirection flow = FlowDirection.LeftToRight, ThemeVariant? theme = null)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = Library(["Pop"], cover);
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new GenresViewModel(lib, player);
        var view = new GenresView { DataContext = vm, FlowDirection = flow };
        var window = new Window { Width = 1200, Height = 700, Content = view, RequestedThemeVariant = theme ?? ThemeVariant.Dark };
        window.Show();
        vm.IsActive = true;
        await PumpUntil(() => vm.Rows.Count == 1 && vm.Rows.All(x => x.HasTileColor));
        var w = new Wall(vm, view, window);
        window.MouseMove(w.Tile.TranslatePoint(new Point(60, 30), window)!.Value);
        await PumpFor(300);
        Assert.Equal(2, w.Actions.Count);
        return w;
    }

    private static ContentPresenter Plate(Button b) => b.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");

    private static Rect Ink(Button b)
    {
        var glyph = b.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single();
        return glyph.RenderedGeometry!.Bounds.TransformToAABB(glyph.TransformToVisual(b)!.Value);
    }

    /// <summary>Hover fills are read off the template part the style sets (a hover transition never
    /// finishes in the headless host), then laid over every colour a tile can be.</summary>
    [AvaloniaFact]
    public async Task HoveredDisc_StaysDarkerThanTheTile_OnEveryTileColour()
    {
        using var w = await Mount();
        var play = w.Actions[0];
        var rest = ((ISolidColorBrush)play.Background!).Color;
        w.Window.MouseMove(play.TranslatePoint(new Point(18, 18), w.Window)!.Value);
        await PumpFor(300);
        Assert.True(play.IsPointerOver);
        var hover = ((ISolidColorBrush)Plate(play).Background!).Color;
        Assert.True(hover.A >= 0xE0, $"hover fill {hover} is a disc, not a tint");
        // Where the discs sit on the tile's diagonal gradient (top left 0 to lower right 1).
        var body = w.Tile.GetVisualDescendants().OfType<Border>().First(x => x.Classes.Contains("genre-tile-body"));
        double W = body.Bounds.Width, H = body.Bounds.Height;
        var ts = new List<double>();
        foreach (var a in w.Actions)
            foreach (var corner in new[] { new Point(0, 0), new Point(36, 0), new Point(0, 36), new Point(36, 36) })
            {
                var p = a.TranslatePoint(corner, body)!.Value;
                ts.Add((p.X * W + p.Y * H) / (W * W + H * H));
            }
        _o.WriteLine($"discs span t {ts.Min():0.00}-{ts.Max():0.00} of the tile's gradient");

        // Covers of every lightness and hue, through the wall's own colouring.
        var covers = new List<Color>();
        for (var v = 0; v <= 255; v += 15) covers.Add(Color.FromRgb((byte)v, (byte)v, (byte)v));
        foreach (var hue in new[] { 0, 30, 60, 120, 180, 220, 270, 320 })
            foreach (var l in new[] { 0.15, 0.3, 0.5, 0.7 })
                covers.Add(new HslColor(1, hue, 0.7, l).ToRgb());
        var worst = double.MaxValue;
        foreach (var cover in covers)
        {
            var fill = GenreTileColors.TileFill(cover);
            var shade = GenreTileColors.TileShade(fill);
            foreach (var t in new[] { ts.Min(), ts.Max() })
            {
                var tile = Lerp(fill, shade, t);
                var restOn = Over(rest, tile);
                var hoverOn = Over(hover, tile);
                var c = Contrast(hoverOn, tile);
                worst = Math.Min(worst, c);
                Assert.True(c >= 1.3, $"cover {cover}: hovered disc {hoverOn} on tile {tile} at {c:0.00}:1");
                Assert.True(Luminance(hoverOn) < Luminance(restOn), $"cover {cover}: the hovered disc {hoverOn} does not deepen from {restOn}");
            }
        }
        _o.WriteLine($"worst hovered disc contrast {worst:0.00}:1");
        // The glyph stays white and readable on the hovered disc.
        Assert.True(Contrast(Colors.White, Over(hover, Colors.Black)) >= 7);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlayAndShuffle_OneDiscSize_NoHoverZoom_GlyphsOfOneHeight_DeadCentre(bool rtl)
    {
        using var w = await Mount(flow: rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight);
        var inks = new List<Rect>();
        foreach (var b in w.Actions)
        {
            Assert.Equal(new Size(36, 36), b.Bounds.Size);
            var ink = Ink(b);
            inks.Add(ink);
            _o.WriteLine($"{b.GetValue(ToolTip.TipProperty)}: disc {b.Bounds.Size} glyph {ink.Width:0.##}x{ink.Height:0.##} centre ({ink.Center.X:0.##},{ink.Center.Y:0.##})");
            Assert.True(Math.Abs(ink.Center.X - 18) < 0.05 && Math.Abs(ink.Center.Y - 18) < 0.05,
                $"glyph box middle ({ink.Center.X:0.##},{ink.Center.Y:0.##}), not the disc's (18,18)");

            // Hovered: the disc keeps its size (no zoom), so the pair stays one size.
            w.Window.MouseMove(b.TranslatePoint(new Point(18, 18), w.Window)!.Value);
            await PumpFor(300);
            Assert.True(b.IsPointerOver);
            var scale = b.RenderTransform?.Value ?? Matrix.Identity;
            Assert.Equal(1, scale.M11, 3);
            Assert.Equal(1, scale.M22, 3);

            if (HeadlessTestApp.RealRendering && w.Window.CaptureRenderedFrame() is { } frame)
            {
                // The disc's corner on screen (right-to-left mirrors the button: its origin is on the right).
                var box = new Rect(b.Bounds.Size).TransformToAABB(b.TransformToVisual(w.Window)!.Value);
                var (dx, dy) = RoundGlyphCentring1212Tests.ContentOffset(frame, box.TopLeft, b.Bounds.Size, inset: 8);
                _o.WriteLine($"  drawn glyph off the middle by ({dx:0.##},{dy:0.##}) px");
                Assert.True(Math.Abs(dx) <= 0.75 && Math.Abs(dy) <= 0.75, $"drawn glyph off the middle by ({dx:0.##},{dy:0.##})");
            }
        }
        Assert.Equal(inks[0].Height, inks[1].Height, 1);
    }

    /// <summary>Opt-in (NOCTIS_TEST_SKIA=1): the drawn hovered disc against the drawn tile.</summary>
    [AvaloniaTheory]
    [InlineData(0x30, 0x30, 0x30)]
    [InlineData(0x10, 0x10, 0x10)]
    [InlineData(0x40, 0x20, 0x60)]
    [InlineData(0xB0, 0x1E, 0x2F)]
    public async Task Pixels_HoveredDiscStandsOutFromTheTile(byte r, byte g, byte b)
    {
        Assert.SkipUnless(HeadlessTestApp.RealRendering, "set NOCTIS_TEST_SKIA=1");
        using var w = await Mount(new SKColor(r, g, b));
        var play = w.Actions[0];
        var c = play.TranslatePoint(new Point(18, 18), w.Window)!.Value;
        w.Window.MouseMove(c);
        await PumpFor(400);
        using var ms = new MemoryStream();
        w.Window.CaptureRenderedFrame()!.Save(ms);
        ms.Position = 0;
        using var bmp = SKBitmap.Decode(ms);
        Color Px(Point p) { var k = bmp.GetPixel((int)Math.Round(p.X), (int)Math.Round(p.Y)); return Color.FromRgb(k.Red, k.Green, k.Blue); }
        var disc = Px(c + new Point(-13, 0));
        var tile = Px(c + new Point(0, -25));
        _o.WriteLine($"tile {tile} hovered disc {disc} {Contrast(disc, tile):0.00}:1");
        Assert.True(Contrast(disc, tile) >= 1.3, $"hovered disc {disc} on tile {tile}");
    }

    /// <summary>The list look's row: the same pair as bare glyphs (no disc), one height, centred.</summary>
    [AvaloniaFact]
    public async Task ListRow_PlayAndShuffle_GlyphsOfOneHeight_DeadCentre()
    {
        using var w = await Mount();
        w.Vm.ViewMode = "list";
        await PumpFor(300);
        var list = w.View.FindControl<ListBox>("GenreList")!;
        var actions = list.GetVisualDescendants().OfType<StackPanel>().First(p => p.Classes.Contains("genre-actions"));
        var buttons = actions.Children.OfType<Button>().ToList();
        Assert.Equal(2, buttons.Count);
        var heights = new List<double>();
        foreach (var b in buttons)
        {
            Assert.Equal(new Size(28, 28), b.Bounds.Size);
            var ink = Ink(b);
            heights.Add(ink.Height);
            _o.WriteLine($"{b.GetValue(ToolTip.TipProperty)}: glyph {ink.Width:0.##}x{ink.Height:0.##} centre ({ink.Center.X:0.##},{ink.Center.Y:0.##})");
            Assert.True(Math.Abs(ink.Center.X - 14) < 0.05 && Math.Abs(ink.Center.Y - 14) < 0.05,
                $"glyph box middle ({ink.Center.X:0.##},{ink.Center.Y:0.##}), not the button's (14,14)");
        }
        Assert.Equal(heights[0], heights[1], 1);
    }
}
