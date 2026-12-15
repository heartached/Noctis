using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #277: pictures of the artist page's Not in Library tab (dark at 100 %, Interface Size
/// 200 %, Light). Real rendering only: NOCTIS_TEST_SKIA=1 and NOCTIS_DISCO_SHOTS_DIR set. Also
/// checks, in any run, that the tab mounts and its tiles lay out inside the page.
/// </summary>
file static class MissingRowShots
{
    public static bool IsSingleOrEpRow(this MissingReleaseRow row) => row.Release.IsSingleOrEp;
}

public class ArtistDiscographyShotsTests : IDisposable
{
    private readonly TestPersistenceService _persistence = new();
    private readonly ITestOutputHelper _o;

    public ArtistDiscographyShotsTests(ITestOutputHelper o)
    {
        _o = o;
        UiScale.Install();
    }

    public void Dispose()
    {
        UiScale.SetFactor(1.0);
        Loc.Instance.SetCulture("en");
        _persistence.Dispose();
    }

    private static readonly (string Title, string Kind, string Date, bool Explicit)[] Releases =
    {
        ("Good Riddance (Deluxe)", "album", "2023-02-24", false),          // owned: hidden
        ("The Secret of Us", "album", "2024-06-21", false),
        ("The Secret of Us (Deluxe)", "album", "2024-10-18", false),       // folds into the plain one
        ("This Is What It Feels Like", "ep", "2021-11-12", false),
        ("Minor", "ep", "2020-07-24", false),
        ("That's So Us (A Very Long Single Title That Has To Wrap Over Two Lines)", "single", "2025-03-07", true),
        ("I Love You, I'm Sorry", "single", "2024-11-01", false),
        ("Risk", "single", "2024-06-04", false),
        ("Close To You", "single", "2024-06-21", false),
        ("Feels Like", "single", "2021-10-06", false),
    };

    /// <summary>Deezer: the search, one page, and covers made on the fly.</summary>
    private sealed class Deezer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith("https://cdn-images.dzcdn.net/", StringComparison.Ordinal))
            {
                var i = int.Parse(url.Split('/')[5]);
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(Cover(i)) });
            }
            var json = url.StartsWith("https://api.deezer.com/search/artist", StringComparison.Ordinal)
                ? """{"data":[{"id":7,"name":"Gracie Abrams","nb_fan":5000}]}"""
                : "{\"data\":[" + string.Join(",", Releases.Select((r, i) =>
                    $$"""{"id":{{100 + i}},"title":{{System.Text.Json.JsonSerializer.Serialize(r.Title)}},"record_type":"{{r.Kind}}","release_date":"{{r.Date}}","explicit_lyrics":{{(r.Explicit ? "true" : "false")}},"cover_medium":"https://cdn-images.dzcdn.net/images/cover/{{i}}/250x250.jpg"}""")) + "]}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
        }

        private static byte[] Cover(int i)
        {
            var hues = new[] { 350f, 210f, 30f, 160f, 280f, 10f, 190f, 50f, 120f, 240f };
            using var bmp = new SKBitmap(250, 250);
            using (var canvas = new SKCanvas(bmp))
            using (var paint = new SKPaint())
            {
                paint.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(250, 250),
                    new[] { SKColor.FromHsl(hues[i % hues.Length], 55, 45), SKColor.FromHsl((hues[i % hues.Length] + 40) % 360, 45, 20) },
                    SKShaderTileMode.Clamp);
                canvas.DrawRect(0, 0, 250, 250, paint);
                paint.Shader = null;
                paint.Color = new SKColor(255, 255, 255, 50);
                canvas.DrawCircle(160, 90, 60, paint);
            }
            using var img = SKImage.FromBitmap(bmp);
            return img.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
        }
    }

    private (ArtistDetailView View, Window Win, ArtistDetailViewModel Vm) Mount(bool light, int width = 1890)
    {
        const string artist = "Gracie Abrams";
        var lib = new FakeLibraryService();
        var id = Guid.NewGuid();
        var album = new Album { Id = id, Name = "Good Riddance", Artist = artist, Year = 2023, Tracks = new List<Track>() };
        for (var i = 0; i < 12; i++)
            album.Tracks.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = artist, AlbumArtist = artist, Album = album.Name, AlbumId = id,
                TrackNumber = i + 1, DiscNumber = 1, Year = 2023, Duration = TimeSpan.FromMinutes(3), FilePath = $"C:/music/{i}.flac",
            });
        album.TrackCount = 12;
        ((List<Album>)lib.Albums).Add(album);
        lib.TrackList.AddRange(album.Tracks);
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var wishlist = new WishlistService(Path.Combine(_persistence.DataDirectory, "wishlist.json"));
        if (!wishlist.Contains(artist, "Minor")) wishlist.Add(new WishlistItem { Artist = artist, Title = "Minor", Kind = "ep" });
        var vm = new ArtistDetailViewModel(artist, lib, player,
            discography: new ArtistDiscographyService(new HttpClient(new Deezer()), _persistence), wishlist: wishlist);
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window
        {
            // Tall enough for every tile (the page scrolls in the app).
            Width = width - ArtistOverviewShotsTests.SidebarInset, Height = 1000 + 1100 * UiScale.Factor, Content = view,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
            Background = new SolidColorBrush(Color.Parse(light ? "#F4F4F6" : "#141414")),
            FontFamily = new FontFamily("fonts:Inter#Inter"),
        };
        win.Show();
        ArtistOverviewShotsTests.Pump(200);
        vm.SelectTabCommand.Execute("missing");
        ArtistDiscographyTabTests.PumpUntil(() => vm.MissingAlbums.Concat(vm.MissingSingles).Count(r => r.HasCover) == 8, 10);
        ArtistOverviewShotsTests.Pump(400);
        return (view, win, vm);
    }

    [AvaloniaFact]
    public void Tab_Mounts_TilesInsideThePage()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var (view, win, vm) = Mount(light: false);
        try
        {
            Assert.Equal(new[] { "The Secret of Us" }, vm.MissingAlbums.Select(r => r.Title));
            Assert.Equal(7, vm.MissingSingles.Count);
            var panel = view.FindControl<StackPanel>("MissingPanel")!;
            Assert.True(panel.IsEffectivelyVisible);
            var tiles = panel.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("missing-tile")).ToList();
            Assert.Equal(8, tiles.Count);
            foreach (var t in tiles)
            {
                var at = t.TranslatePoint(new Point(0, 0), panel)!.Value;
                Assert.True(at.X >= 0 && at.X + t.Bounds.Width <= panel.Bounds.Width + 0.5, $"tile at {at.X}+{t.Bounds.Width} in {panel.Bounds.Width}");
            }
            // The wished one keeps its check visible; the others show it on hover only.
            var wished = tiles.Single(t => (t.DataContext as MissingReleaseRow)?.Title == "Minor")
                .GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("tile-play"));
            Assert.True(wished.Classes.Contains("wished"));
            Assert.Equal(1, wished.Opacity);
            // Owner 12-07: greyed like a Similar Artists portrait the library lacks, with the same
            // note under the caption, inside the tile (the tile is one line taller for it).
            var similarNote = Loc.Instance["ArtistDetail.NotInLibrary"];
            Assert.Equal(vm.TileHeight + 16, vm.MissingTileHeight);
            foreach (var t in tiles)
            {
                var cover = t.GetVisualDescendants().OfType<Noctis.Controls.CachedImage>().Single(c => c.Classes.Contains("missing-cover"));
                Assert.Equal(0.5, cover.GetBaseValue(Visual.OpacityProperty).GetValueOrDefault(1.0));
                var note = t.GetVisualDescendants().OfType<TextBlock>().Single(b => b.Classes.Contains("missing-note"));
                Assert.Equal(similarNote, note.Text);
                Assert.Equal((11.0, 0.45), (note.FontSize, note.Opacity));
                var noteEnd = note.TranslatePoint(new Point(0, note.Bounds.Height), t)!.Value.Y;
                Assert.True(note.Bounds.Height > 8 && noteEnd <= t.Bounds.Height + 0.5, $"note ends {noteEnd} in a tile {t.Bounds.Height} high");
            }
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Tab_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_DISCO_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        foreach (var (name, light, scale, width) in new[]
                 {
                     ("Not in Library tab, dark", false, 1.0, 1890),
                     ("Not in Library tab, Interface Size 200", false, 2.0, 2560),
                     ("Not in Library tab, light", true, 1.0, 1890),
                 })
        {
            UiScale.SetFactor(scale);
            var (view, win, _) = Mount(light, width);
            try
            {
                // From the tab strip down: the hero is the Overview's subject, not this one's.
                var panel = view.FindControl<StackPanel>("MissingPanel")!;
                // The first single drawn as when the pointer is over it (no pointer headless).
                var hovered = panel.GetVisualDescendants().OfType<Button>()
                    .First(b => b.Classes.Contains("missing-tile") && (b.DataContext as MissingReleaseRow)?.IsSingleOrEpRow() == true);
                foreach (var part in hovered.GetVisualDescendants().OfType<Control>()
                             .Where(c => c.Classes.Contains("tile-play") || c.Classes.Contains("tile-more")))
                    part.Opacity = 1;
                foreach (var dim in hovered.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("tile-dim")))
                    dim.Opacity = 0.3;
                ArtistOverviewShotsTests.Pump(300);
                var top = panel.TranslatePoint(new Point(0, 0), win)!.Value;
                var bottom = panel.TranslatePoint(new Point(0, panel.Bounds.Height), win)!.Value;
                var full = Path.Combine(dir, $"_{name}-full.png");
                win.CaptureRenderedFrame()!.Save(full);
                var path = Path.Combine(dir, $"{name}.png");
                ArtistOverviewShotsTests.Crop(full, path, new SKRectI(0, (int)(top.Y - 70 * scale), int.MaxValue, (int)(bottom.Y + 30 * scale)));
                File.Delete(full);
                _o.WriteLine($"{path}  panel y {top.Y:0}..{bottom.Y:0}");
            }
            finally
            {
                win.Close();
                UiScale.SetFactor(1.0);
            }
        }
    }
}
