using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-18 (Home): the arrows sit dead centre in their small circles, the Show pill's arrow
/// is as bold as the others, and Cover Flow's layout tiles wear the glyphs Settings shows.
/// The owner's screenshot (125 % scaling) had the 14px PathIcon chevrons about half a pixel
/// left of the circle's middle and the menu's 11px one half a pixel up and left: a PathIcon
/// places its glyph at the left of a box rounded up to whole pixels, and 11 in 28 leaves 8.5.
/// Now each glyph is a LineIcon as large as its circle, drawn about the grid's middle, so the
/// two centres are the same point whatever the scaling rounds the circle to.
/// </summary>
public class HomeRoundGlyphs1218Tests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis", "Views"))) return dir.FullName;
        throw new DirectoryNotFoundException("repo root");
    }

    private static async Task<(HomeView View, Window Window, HomeViewModel Home)> Mount()
    {
        TestStyles.Ensure();
        var lib = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var log = new FakeHistoryLog();
        var settings = new SettingsViewModel(persistence, lib, new FakeHistoryLog());
        var home = new HomeViewModel(player, lib, new SidebarViewModel(persistence, lib), playHistory: log, settings: settings);
        // Enough songs for Last Played and Most Played to page: their arrows show.
        for (var i = 0; i < 30; i++)
        {
            var album = new Noctis.Models.Album { Id = Guid.NewGuid(), Name = $"M{i:00}", Artist = "A", Year = 2020 };
            var t = new Noctis.Models.Track
            {
                // Every second song explicit; the last one played has a title too long for its tile.
                Id = Guid.NewGuid(), Title = i == 29 ? "A Title That Is Much Too Long For A Last Played Tile To Show In Full On One Line" : $"M{i:00} 1",
                Artist = "A", AlbumArtist = "A", Album = album.Name, AlbumId = album.Id,
                TrackNumber = 1, Duration = TimeSpan.FromSeconds(180), FilePath = $"C:/m/{album.Name}/1.mp3",
                DateAdded = DateTime.UtcNow, PlayCount = 100 - i, IsExplicit = i % 2 == 1,
            };
            album.Tracks.Add(t);
            lib.TrackList.Add(t);
            ((System.Collections.Generic.List<Noctis.Models.Album>)lib.Albums).Add(album);
            log.RecordPlay(t);
        }
        await home.RefreshAsync();
        var view = new HomeView { DataContext = home };
        var window = new Window { Width = 1400, Height = 1200, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        home.SetMostPlayedCountCommand.Execute("24"); // six columns, three in view
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return (view, window, home);
    }

    [AvaloniaFact]
    public async Task RoundHeadingButtons_DrawTheirChevronAboutTheCirclesMiddle()
    {
        var (view, window, home) = await Mount();
        try
        {
            var rounds = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("home-round") && b.IsEffectivelyVisible).ToList();
            Assert.Contains(rounds, b => b.Name == "MostPlayedBack");
            Assert.Contains(rounds, b => b.Name == "MostPlayedNext");
            Assert.Contains(rounds, b => b.Classes.Contains("home-section-menu"));
            foreach (var button in rounds)
            {
                var what = button.Name ?? string.Join(' ', button.Classes);
                Assert.Empty(button.GetVisualDescendants().OfType<PathIcon>());
                var icon = button.GetVisualDescendants().OfType<LineIcon>().Single();

                // The glyph's own shape: its middle is the 24 grid's middle.
                var shape = icon.Data!.Bounds;
                Assert.True(Math.Abs(shape.Center.X - LineIcon.Grid / 2) < 0.001 && Math.Abs(shape.Center.Y - LineIcon.Grid / 2) < 0.001,
                    $"{what}: glyph middle {shape.Center}");

                // The icon covers the circle exactly: one box, one middle, at every scaling.
                var side = button.Classes.Contains("home-section-menu") ? 28 : 30;
                Assert.Equal(new Size(side, side), button.Bounds.Size);
                Assert.Equal(button.Bounds.Size, icon.Bounds.Size);
                Assert.Equal(new Point(0, 0), icon.TranslatePoint(default, button)!.Value);

                // Bold, one weight for the whole set: about 2 px strokes.
                var stroke = icon.StrokeThickness * icon.Bounds.Width / LineIcon.Grid;
                Assert.InRange(stroke, 2.0, 2.3);
            }

            // The Show pill's arrow: a stroked chevron of the same weight class, not the thin
            // 0.6 px combo-box glyph it wore.
            var pill = view.FindControl<Button>("MostPlayedCountPill")!;
            Assert.Empty(pill.GetVisualDescendants().OfType<PathIcon>());
            var arrow = pill.GetVisualDescendants().OfType<LineIcon>().Single();
            Assert.InRange(arrow.StrokeThickness * arrow.Bounds.Width / LineIcon.Grid, 1.75, 2.3);
        }
        finally { window.Close(); home.Dispose(); }
    }

    /// <summary>Owner 12-18: Last Played's E badge sits right beside the title (6 px, as in the
    /// Most Played rows), not at the tile's right end; a long title trims before it.</summary>
    [AvaloniaFact]
    public async Task LastPlayedTile_ExplicitBadge_SitsBesideTheTitle()
    {
        var (view, window, home) = await Mount();
        try
        {
            var tiles = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("home-lp-tile") && ((Noctis.Models.TopSongRow)b.DataContext!).Track.IsExplicit).ToList();
            Assert.True(tiles.Count >= 2, $"{tiles.Count} explicit tiles");
            var sawLong = false;
            foreach (var tile in tiles)
            {
                var track = ((Noctis.Models.TopSongRow)tile.DataContext!).Track;
                var title = tile.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == track.Title);
                var badge = tile.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("explicit-badge"));
                Assert.True(badge.IsEffectivelyVisible);
                // The tile's content column (the tile itself has padding around it).
                var column = tile.GetVisualDescendants().OfType<StackPanel>().First();
                var titleAt = title.TranslatePoint(default, column)!.Value;
                var badgeAt = badge.TranslatePoint(default, column)!.Value;
                Assert.Equal(0, titleAt.X, 0.6);
                Assert.Equal(titleAt.X + title.Bounds.Width + 6, badgeAt.X, 0.6);
                Assert.True(badgeAt.X + badge.Bounds.Width <= column.Bounds.Width + 0.5, $"{track.Title}: badge past the tile");
                if (track.Title.Length > 40)
                {
                    sawLong = true;
                    // Trimmed: the title takes what the badge leaves and the badge follows the
                    // ellipsis, at most a letter or two short of the line's end.
                    Assert.InRange(badgeAt.X + badge.Bounds.Width, column.Bounds.Width - 30, column.Bounds.Width + 0.5);
                }
                else
                {
                    Assert.True(badgeAt.X + badge.Bounds.Width < column.Bounds.Width - 40, $"{track.Title}: badge still at the right end");
                }
            }
            Assert.True(sawLong, "no long title among the explicit tiles");
        }
        finally { window.Close(); home.Dispose(); }
    }

    /// <summary>NOCTIS_TEST_SKIA=1: the drawn pixels. The ink's middle against the circle's, for
    /// every round heading button; NOCTIS_HOME_GLYPH_SHOT names a PNG to keep.</summary>
    [AvaloniaFact]
    public async Task RoundHeadingButtons_InkIsCentred_InTheDrawnPixels()
    {
        if (!HeadlessTestApp.RealRendering) return;
        var (view, window, home) = await Mount();
        try
        {
            for (var i = 0; i < 20; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                await Task.Delay(10);
            }
            var frame = window.CaptureRenderedFrame()!;
            if (Environment.GetEnvironmentVariable("NOCTIS_HOME_GLYPH_SHOT") is { Length: > 0 } shot) frame.Save(shot);
            var w = frame.PixelSize.Width;
            var h = frame.PixelSize.Height;
            var px = new byte[w * h * 4];
            var handle = GCHandle.Alloc(px, GCHandleType.Pinned);
            try { frame.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), px.Length, w * 4); }
            finally { handle.Free(); }
            double Lum(int x, int y) { var o = (y * w + x) * 4; return 0.114 * px[o] + 0.587 * px[o + 1] + 0.299 * px[o + 2]; }

            var rounds = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("home-round") && b.IsEffectivelyVisible).ToList();
            Assert.NotEmpty(rounds);
            foreach (var button in rounds)
            {
                var what = button.Name ?? string.Join(' ', button.Classes);
                var at = button.TranslatePoint(default, window)!.Value;
                if (at.Y < 0 || at.Y + button.Bounds.Height > h) continue; // below the window
                var (cx, cy) = (at.X + button.Bounds.Width / 2, at.Y + button.Bounds.Height / 2);
                // The circle's own fill, read beside the glyph; the ink is what differs from it
                // inside the middle 18 px.
                var fill = Lum((int)(cx - 9), (int)(cy - 9));
                double sum = 0, sx = 0, sy = 0;
                for (var y = (int)(cy - 9); y < (int)(cy + 9); y++)
                    for (var x = (int)(cx - 9); x < (int)(cx + 9); x++)
                    {
                        var ink = Math.Abs(Lum(x, y) - fill);
                        if (ink < 4) continue;
                        sum += ink; sx += ink * (x + 0.5); sy += ink * (y + 0.5);
                    }
                Assert.True(sum > 0, $"{what}: no glyph drawn");
                var (dx, dy) = (sx / sum - cx, sy / sum - cy);
                // A chevron's ink leans toward its point by design (about 1 px along its axis);
                // across its axis it must be dead centre.
                var acrossAxis = button.Classes.Contains("home-section-menu") ? dx : dy;
                Assert.True(Math.Abs(acrossAxis) < 0.05, $"{what}: ink middle off by {dx:0.00}, {dy:0.00}");
            }
        }
        finally { window.Close(); home.Dispose(); }
    }

    /// <summary>Cover Flow's layouts are drawn once (Icons.axaml) and shown by both places that
    /// offer them, so the View menu's tiles and Settings cannot drift apart again.</summary>
    [Fact]
    public void CoverFlowLayoutGlyphs_AreOneDrawing_ForTheViewMenuAndSettings()
    {
        var root = RepoRoot();
        var icons = File.ReadAllText(Path.Combine(root, "src", "Noctis.UI", "Assets", "Icons.axaml"));
        var menu = File.ReadAllText(Path.Combine(root, "src", "Noctis", "Views", "MainWindow.axaml"));
        var settings = File.ReadAllText(Path.Combine(root, "src", "Noctis", "Views", "SettingsView.axaml"));
        foreach (var layout in new[] { "Classic", "Cascade", "Collage" })
        {
            Assert.Contains($"<ControlTemplate x:Key=\"CoverFlow{layout}Glyph\">", icons);
            var use = $"Template=\"{{StaticResource CoverFlow{layout}Glyph}}\"";
            Assert.Equal(1, menu.Split(use).Length - 1);
            Assert.Equal(1, settings.Split(use).Length - 1);
            Assert.DoesNotContain($"CoverFlow{layout}Icon", icons + menu + settings);
        }
        // Grid and the Albums Carousel the same way (12-18): Settings > Albums View shows the
        // templates the View menu's tiles resolve from their icon keys (IconKeyConverter.TileGlyph),
        // and the one-colour geometries are the same shapes: all filled, no outline.
        foreach (var name in new[] { "GridView", "AlbumCarousel" })
        {
            Assert.Contains($"<ControlTemplate x:Key=\"{name}Glyph\">", icons);
            Assert.Equal(1, settings.Split($"Template=\"{{StaticResource {name}Glyph}}\"").Length - 1);
        }
        // The Cover Flow and Carousel geometries are different drawings.
        string Geometry(string key)
        {
            var at = icons.IndexOf($"<StreamGeometry x:Key=\"{key}\">", StringComparison.Ordinal);
            Assert.True(at >= 0, key);
            var from = icons.IndexOf('>', at) + 1;
            return icons[from..icons.IndexOf('<', from)];
        }
        Assert.NotEqual(Geometry("AlbumCarouselIcon"), Geometry("CoverFlowIcon"));
        Assert.Equal(5, Geometry("CoverFlowIcon").Count(c => c == 'Z'));     // five covers
        Assert.Equal(3, Geometry("AlbumCarouselIcon").Count(c => c == 'Z')); // three cards
        Assert.Equal(4, Geometry("GridViewIcon").Count(c => c == 'Z'));      // four covers
    }
}
