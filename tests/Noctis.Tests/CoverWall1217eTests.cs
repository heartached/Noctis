using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Rectangle = Avalonia.Controls.Shapes.Rectangle;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The tilted cover wall shared by the genre page and the playlist page (12-17e: one control,
/// <see cref="CoverWall"/>, out of GenreDetailView). The genre page's header must come out exactly
/// as before: same covers in the same places, same shade, scrim and fade.
/// </summary>
public sealed class CoverWall1217eTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-coverwall-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _o;

    public CoverWall1217eTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    internal static readonly SKColor[] Palette =
    [
        new(0xB0, 0x1E, 0x2F), new(0xE8, 0x7E, 0xB4), new(0x6B, 0x3F, 0xA0), new(0xD9, 0x3B, 0x2B),
        new(0x3E, 0x8E, 0xF0), new(0xE0, 0x7A, 0x2E), new(0xF2, 0xC2, 0x1B), new(0x1F, 0x8A, 0x8A),
        new(0x4F, 0x9A, 0x3A), new(0x8A, 0x5A, 0x3A), new(0xF4, 0xEE, 0xE0), new(0x14, 0x14, 0x14),
    ];

    private FakeLibraryService GenreLibrary(int albums)
    {
        var lib = new FakeLibraryService();
        for (var a = 0; a < albums; a++)
        {
            var artist = $"Artist {a % 5}";
            var album = new Album
            {
                Id = new Guid(a + 1, 0, 0, new byte[8]), Name = $"Album {a:00}", Artist = artist, Year = 2000 + a,
                ArtworkPath = ArtistOverviewShotsTests.Art(_dir, $"cover{a}", Palette[a % Palette.Length], Palette[(a * 5 + 3) % Palette.Length]),
            };
            for (var t = 0; t < 3; t++)
            {
                var track = new Track
                {
                    Id = new Guid(a + 1, (short)(t + 1), 0, new byte[8]), Title = $"Song {a}-{t}", Artist = artist, AlbumArtist = artist,
                    Album = album.Name, AlbumId = album.Id, Genre = "Rock", TrackNumber = t + 1,
                    Duration = TimeSpan.FromMinutes(3), PlayCount = (a * 7 + t) % 11,
                    FilePath = Path.Combine(_dir, "m", $"{a}-{t}.flac"), AlbumArtworkPath = album.ArtworkPath,
                };
                album.Tracks.Add(track);
                lib.TrackList.Add(track);
            }
            album.TrackCount = album.Tracks.Count;
            ((List<Album>)lib.Albums).Add(album);
        }
        foreach (var artist in lib.TrackList.Select(t => t.Artist).Distinct())
            lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = artist, AlbumCount = 1, TrackCount = 3 });
        return lib;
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

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 8000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Pump(1);
            await Task.Delay(5);
        }
        Pump();
    }

    /// <summary>The header as numbers: its size, each cover's corners in the header's space
    /// (turn included) with the cover it shows, and the three page-colour brushes.</summary>
    internal static string Describe(Grid hero, string dir)
    {
        var sb = new StringBuilder();
        string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        sb.AppendLine($"hero {F(hero.Bounds.Width)}x{F(hero.Bounds.Height)}");
        var covers = hero.GetVisualDescendants().OfType<CachedImage>()
            .Where(i => i.FindAncestorOfType<Border>() is { Width: 200 })
            .ToList();
        sb.AppendLine($"covers {covers.Count}");
        foreach (var image in covers)
        {
            var slot = (Border)image.Parent!;
            var m = slot.TransformToVisual(hero)!.Value;
            var a = new Point(0, 0).Transform(m);
            var b = new Point(slot.Bounds.Width, slot.Bounds.Height).Transform(m);
            sb.AppendLine($"{F(a.X)},{F(a.Y)} {F(b.X)},{F(b.Y)} r{slot.CornerRadius.TopLeft} {Path.GetFileName(image.SourcePath)} dw{image.DecodeWidth} {image.Stretch} vis{image.IsEffectivelyVisible}");
        }
        foreach (var name in new[] { "HeroWallShade", "HeroNameScrim", "HeroPageFade" })
        {
            var c = hero.FindControl<Control>(name) ?? hero.GetVisualDescendants().OfType<Control>().FirstOrDefault(x => x.Name == name);
            IBrush? brush = c switch { Rectangle r => r.Fill, Border bd => bd.Background, _ => null };
            sb.Append(name).Append(' ').Append(c == null ? "missing" : $"{F(c.Bounds.Y)} {F(c.Bounds.Height)} ");
            if (brush is LinearGradientBrush g)
                foreach (var s in g.GradientStops) sb.Append($"[{s.Color} {F(s.Offset)}]");
            else sb.Append(brush?.ToString() ?? "none");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>Mounts the genre page; dumps its header (and a picture of it under real Skia).
    /// NOCTIS_COVERWALL_OUT names a file to write the description to (before / after the move).</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenreHeader_Dump(bool light)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = GenreLibrary(14);
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        using var vm = new GenreDetailViewModel("Rock", lib, player);
        var view = new GenreDetailView { DataContext = vm };
        var window = new Window { Width = 1394, Height = 900, Content = view, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        window.Show();
        try
        {
            await PumpUntil(() => vm.IsLoaded);
            Pump(10);
            var hero = view.FindControl<Grid>("Hero")!;
            await PumpUntil(() => hero.GetVisualDescendants().OfType<CachedImage>().Where(i => i.IsEffectivelyVisible).All(i => i.Source != null), 5000);
            Pump(10);
            var text = Describe(hero, _dir);
            _o.WriteLine(text);
            // The header as GenreDetailView drew it before the wall moved into CoverWall (dumped from
            // the old code at 3a6cf2644's lead merge, G:/NoctisWT/scripts-1217e-playlist/genre-before-*):
            // every cover's corners, path, decode width and stretch, and the shade, scrim and fade.
            Assert.StartsWith("hero 1394.00x594.00\r\ncovers 40\r\n-180.14,-148.25 36.53,33.56 r12 cover9.png dw400 UniformToFill visTrue".Replace("\r\n", Environment.NewLine), text);
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))));
            Assert.Equal(light ? "25907e11b201409e7605128ebe85f2d1" : "cf4dbbf2b7630d1b59d6dc250b93480a", hash);
            var outFile = Environment.GetEnvironmentVariable("NOCTIS_COVERWALL_OUT");
            if (!string.IsNullOrEmpty(outFile))
            {
                File.WriteAllText(outFile + (light ? "-light.txt" : "-dark.txt"), text);
                if (HeadlessTestApp.RealRendering)
                {
                    using var frame = window.CaptureRenderedFrame()!;
                    frame.Save(outFile + (light ? "-light.png" : "-dark.png"));
                }
            }
        }
        finally { window.Close(); Pump(); }
    }

    // ── The control on its own ──

    [AvaloniaFact]
    public void Wall_FillsTheBand_TurnedAndCentred_AndRebuildsOnlyForNewCovers()
    {
        var wall = new CoverWall { Covers = ["a.png", "b.png", "c.png"] };
        var window = new Window { Width = 1000, Height = 430, Content = wall };
        window.Show();
        try
        {
            Pump(5);
            var (columns, rows) = CoverWall.WallSizeFor(1000, 430);
            Assert.Equal((columns, rows), (wall.Columns, wall.Rows));
            Assert.Equal(columns * rows, wall.Grid.Children.Count);
            Assert.Equal(columns * CoverWall.Tile, wall.Grid.Width);
            Assert.Equal((1000 - wall.Grid.Width) / 2, Canvas.GetLeft(wall.Grid));
            Assert.Equal((430 - wall.Grid.Height) / 2, Canvas.GetTop(wall.Grid));
            Assert.Equal(-5, ((RotateTransform)wall.Grid.RenderTransform!).Angle);
            Assert.False(wall.IsHitTestVisible);
            var builds = wall.BuildCount;

            // The same covers handed again (a library update): nothing is built.
            wall.Covers = ["a.png", "b.png", "c.png"];
            Pump();
            Assert.Equal(builds, wall.BuildCount);

            // New covers: the slots are filled again, the controls kept.
            var first = wall.Grid.Children[0];
            wall.Covers = ["d.png", "e.png"];
            Pump();
            Assert.Equal(builds + 1, wall.BuildCount);
            Assert.Same(first, wall.Grid.Children[0]);
            Assert.Equal("d.png", ((CachedImage)((Border)wall.Grid.Children[0]).Child!).SourcePath);

            // Left the window: no slot stays behind; back, they are built again.
            window.Content = null;
            Pump();
            Assert.Empty(wall.Grid.Children);
            window.Content = wall;
            Pump(5);
            Assert.Equal(columns * rows, wall.Grid.Children.Count);

            wall.Covers = [];
            Pump();
            Assert.Empty(wall.Grid.Children);
        }
        finally { window.Close(); Pump(); }
    }
}
