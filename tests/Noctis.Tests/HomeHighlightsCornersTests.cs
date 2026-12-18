using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-18 (a screenshot of the Highlights cards' bottom edge): "in the corners theres a visual weird
/// bug". The cards cut their rounded corners with ClipToBounds, which clipped the cover and the dark scrim
/// over it each on its own: on the curve's edge pixels the scrim covered as little of the cover as the
/// cover covered of the page, and the cover showed through as a light rim. Real Skia renders (runs with
/// NOCTIS_TEST_SKIA=1) of the five cards at 100, 125 and 150 % scaling, at rest and under the pointer, on
/// the Gray and Light themes: outside each rounded corner the page shows, on the curve no pixel is lighter
/// than both the card and the page, and inside the bottom edge there is no lighter band. The pixel test
/// uses flat covers (one colour, so the card next to the curve is known); with NOCTIS_HOME_SHOTS_ART (the
/// mockup's img folder) and NOCTIS_HOME_CORNERS_DIR the real covers are rendered too, and every frame and
/// the cards' rectangles are written there for cropping.
/// </summary>
[Collection("Localization")]
public class HomeHighlightsCornersTests
{
    private static readonly string[] Cards = { "ContinueCard", "WeekCard", "NewestCard", "TopArtistCard", "FavoritesCard" };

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
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(2); }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>A library that fills all five cards: a song left off on, a week's album, the newest album,
    /// top artists with pictures, favourites.</summary>
    private static (FakeLibraryService Lib, FakeHistoryLog Log, Track Current) Seed(Func<string, string?> Img)
    {
        var lib = new FakeLibraryService();
        var log = new FakeHistoryLog();
        var now = DateTime.UtcNow;
        Track Add(string title, string artist, string album, string cover, int plays, double addedDaysAgo = 60)
        {
            var existing = lib.Albums.FirstOrDefault(a => a.Name == album);
            var albumId = existing?.Id ?? Guid.NewGuid();
            var t = new Track
            {
                Id = Guid.NewGuid(), Title = title, Artist = artist, AlbumArtist = artist, Album = album, AlbumId = albumId,
                Duration = TimeSpan.FromSeconds(200), PlayCount = plays, AlbumArtworkPath = Img(cover),
                FilePath = $"C:/m/{album}/{title}.mp3", DateAdded = now.AddDays(-addedDaysAgo), Year = 2020,
                TrackNumber = (existing?.Tracks.Count ?? 0) + 1,
            };
            if (existing == null)
            {
                existing = new Album { Id = albumId, Name = album, Artist = artist, Year = 2020, ArtworkPath = Img(cover) };
                ((List<Album>)lib.Albums).Add(existing);
            }
            existing.Tracks.Add(t);
            lib.TrackList.Add(t);
            return t;
        }
        var current = Add("Respuesta", "6ix9ine", "Respuesta - Single", "cv_respuesta.jpg", 1);
        var tattle = new[] { Add("GOOBA", "6ix9ine", "TattleTales", "tattletales.jpg", 11), Add("YAYA", "6ix9ine", "TattleTales", "tattletales.jpg", 6) };
        var others = new[]
        {
            Add("Thriller", "Michael Jackson", "Thriller", "cv_thriller.jpg", 6), Add("Janice STFU", "Drake", "ICEMAN", "cv_iceman.jpg", 23, 0.1),
            Add("Lucid Dreams", "Juice WRLD", "Goodbye & Good Riddance", "c10.jpg", 9), Add("Bori", "6ix9ine", "Bori - Single", "cv_bori.jpg", 3),
            Add("Mean It", "Gracie Abrams", "Mean It - Single", "cv_meanit.jpg", 5), Add("Tutu (Sped Up)", "10X", "Tutu - Single", "cv_tutu.jpg", 2),
        };
        foreach (var (name, pic) in new[] { ("6ix9ine", "face.jpg"), ("Drake", "a_drake.jpg"), ("Juice WRLD", "a_juice.jpg"), ("Michael Jackson", "") })
            lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = name, ImagePath = pic.Length > 0 ? Img(pic) : null });
        var week = new List<(Track, DateTime)>();
        for (var i = 0; i < 12; i++) week.Add((tattle[i % 2], now.AddHours(-(i * 7 + 30))));
        for (var i = 0; i < others.Length; i++) week.Add((others[i], now.AddHours(-(others.Length - i) - 1)));
        week.Add((current, now.AddMinutes(-20)));
        foreach (var (t, at) in week.OrderBy(x => x.Item2)) log.Seed(t, at);
        for (var i = 0; i < others.Length; i++)
        {
            others[i].IsFavorite = true;
            others[i].FavoritedAt = now.AddDays(-i - 0.5);
        }
        return (lib, log, current);
    }

    private sealed record Shot(string Tag, double Scale, string Theme, bool Hover, WriteableBitmap Frame, Dictionary<string, Rect> Cards, Color Page);

    /// <summary>Renders the Home page at <paramref name="scale"/> and returns the frame, each card's rectangle
    /// (device pixels) and the page colour.</summary>
    private static List<Shot> Render(Func<string, string?> art, IEnumerable<(double Scale, string Theme)> runs)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        try { FontManager.Current.AddFontCollection(new Avalonia.Fonts.Inter.InterFontCollection()); }
        catch (ArgumentException) { }
        var host = Application.Current!;
        var oldVariant = host.RequestedThemeVariant;
        var app = new Noctis.App { ThemeHost = host };
        var shots = new List<Shot>();
        try
        {
            app.SetAccent("#E5484D");
            foreach (var (scale, theme) in runs)
            {
                app.SetTheme(theme);
                var (lib, log, current) = Seed(art);
                var persistence = new TestPersistenceService();
                var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
                player.Duration = current.Duration;
                player.Position = TimeSpan.FromSeconds(112);
                player.CurrentTrack = current;
                var home = new HomeViewModel(player, lib, new SidebarViewModel(persistence, lib), playHistory: log);
                Wait(home.RefreshAsync());
                var view = new HomeView { DataContext = home };
                var surface = new Border { Child = view };
                surface.Bind(Border.BackgroundProperty, surface.GetResourceObservable("AppMainBackground"));
                var window = new Window { Width = 1920, Height = 1000, Content = surface };
                window.RequestedThemeVariant = theme == Noctis.App.ThemeLight ? ThemeVariant.Light : ThemeVariant.Dark;
                if (Math.Abs(scale - 1) > 1e-9) window.SetRenderScaling(scale);
                window.Show();
                try
                {
                    Pump(600);
                    Pump(900); // the colour pass decodes covers off the UI thread
                    foreach (var hover in new[] { false, true })
                    {
                        var rects = new Dictionary<string, Rect>();
                        foreach (var name in Cards)
                        {
                            var card = view.GetVisualDescendants().OfType<Panel>().Single(p => p.Name == name);
                            Assert.True(card.IsEffectivelyVisible, name + " is not shown");
                            var at = card.TranslatePoint(default, window)!.Value;
                            rects[name] = new Rect(at.X * scale, at.Y * scale, card.Bounds.Width * scale, card.Bounds.Height * scale);
                        }
                        if (hover)
                        {
                            // The pointer over each card in turn: the frame keeps the last one's hover; the
                            // others are captured one by one below.
                            foreach (var name in Cards)
                            {
                                var r = rects[name];
                                window.MouseMove(new Point((r.X + r.Width / 2) / scale, (r.Y + r.Height * 0.3) / scale));
                                Pump(250);
                                shots.Add(new Shot($"{Tag(scale, theme)}-hover-{name}", scale, theme, true, window.CaptureRenderedFrame()!, new() { [name] = r }, PageColour(view, window)));
                            }
                            window.MouseMove(new Point(2, 2));
                            Pump(250);
                        }
                        else shots.Add(new Shot(Tag(scale, theme), scale, theme, false, window.CaptureRenderedFrame()!, rects, PageColour(view, window)));
                    }
                }
                finally
                {
                    window.Close();
                    home.Dispose();
                }
            }
        }
        finally
        {
            foreach (var layer in host.Resources.MergedDictionaries.OfType<Noctis.Helpers.ResourceLayer>().ToList())
                host.Resources.MergedDictionaries.Remove(layer);
            host.RequestedThemeVariant = oldVariant;
        }
        return shots;
    }

    private static string Tag(double scale, string theme) => $"{(int)Math.Round(scale * 100)}-{theme}";

    private static Color PageColour(Control view, Window window) =>
        view.TryFindResource("AppMainBackground", view.ActualThemeVariant, out var b) && b is ISolidColorBrush s ? s.Color : Colors.Magenta;

    private static Color[,] Pixels(Bitmap bitmap)
    {
        var size = bitmap.PixelSize;
        var raw = new byte[size.Width * size.Height * 4];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(raw, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { bitmap.CopyPixels(new PixelRect(size), handle.AddrOfPinnedObject(), raw.Length, size.Width * 4); }
        finally { handle.Free(); }
        var px = new Color[size.Width, size.Height];
        for (var y = 0; y < size.Height; y++)
            for (var x = 0; x < size.Width; x++)
            {
                var i = (y * size.Width + x) * 4;
                px[x, y] = Color.FromRgb(raw[i + 2], raw[i + 1], raw[i]); // BGRA
            }
        return px;
    }

    private static double Luma(Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;

    private static int Diff(Color a, Color b) => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    /// <summary>
    /// Each card's corners and bottom edge: (1) every pixel more than 1.5 px outside the rounded shape
    /// (radius 12 at the scale) and inside the card's box is the page colour; (2) along the bottom edge,
    /// away from the corners, the rows just inside the edge are no lighter than the rows a few pixels
    /// further in (no band of a lighter fill or a squared inner edge showing through); (3) with
    /// <paramref name="rim"/> (flat covers), no pixel on the curve is lighter than both the card next to
    /// it and the page, beyond the cards' faint 6 % white inner edge.
    /// </summary>
    private static List<string> Defects(Shot shot, bool rim)
    {
        var px = Pixels(shot.Frame);
        var problems = new List<string>();
        var r = 12 * shot.Scale;
        foreach (var (name, rect) in shot.Cards)
        {
            var left = rect.X; var right = rect.Right; var bottom = rect.Bottom; var top = rect.Y;
            // (1) Outside the rounded corners (all four).
            foreach (var (cx, cy, sx, sy) in new[] { (left + r, bottom - r, -1, 1), (right - r, bottom - r, 1, 1), (left + r, top + r, -1, -1), (right - r, top + r, 1, -1) })
            {
                var bad = 0; var worst = 0;
                for (var y = (int)Math.Floor(Math.Min(cy, cy + sy * r)); y <= (int)Math.Ceiling(Math.Max(cy, cy + sy * r)); y++)
                    for (var x = (int)Math.Floor(Math.Min(cx, cx + sx * r)); x <= (int)Math.Ceiling(Math.Max(cx, cx + sx * r)); x++)
                    {
                        if (x < 0 || y < 0 || x >= px.GetLength(0) || y >= px.GetLength(1)) continue;
                        var inBox = x + 0.5 >= left && x + 0.5 <= right && y + 0.5 >= top && y + 0.5 <= bottom;
                        var d = Math.Sqrt(Math.Pow(x + 0.5 - cx, 2) + Math.Pow(y + 0.5 - cy, 2));
                        if (!inBox || d <= r + 1.5) continue;
                        var diff = Diff(px[x, y], shot.Page);
                        if (diff > 6) { bad++; worst = Math.Max(worst, diff); }
                    }
                if (bad > 0) problems.Add($"{shot.Tag} {name} corner ({(sx < 0 ? "left" : "right")} {(sy > 0 ? "bottom" : "top")}): {bad} px outside the curve are not the page (worst {worst})");

                // (3) On the curve itself: an edge pixel is the card at some coverage over the page, so it is
                // never lighter than both (allowing the faint 6 % white inner edge the cards draw).
                var rims = 0; var rimWorst = 0.0;
                for (var step = 0; rim && step <= 24; step++)
                {
                    var angle = step / 24.0 * Math.PI / 2;
                    var (ux, uy) = (sx * Math.Cos(angle), sy * Math.Sin(angle));
                    var ix = (int)Math.Floor(cx + ux * (r - 4)); var iy = (int)Math.Floor(cy + uy * (r - 4));
                    if (ix < 0 || iy < 0 || ix >= px.GetLength(0) || iy >= px.GetLength(1)) continue;
                    // Channel by channel: the cover bleeding through shows in its own colour.
                    static double Ceiling(byte page, byte fill) { var c = Math.Max(page, fill); return c + 0.06 * (255 - c) + 5; }
                    var card = px[ix, iy];
                    for (var t = -1.5; t <= 1.5; t += 0.5)
                    {
                        var x = (int)Math.Floor(cx + ux * (r + t)); var y = (int)Math.Floor(cy + uy * (r + t));
                        if (x < 0 || y < 0 || x >= px.GetLength(0) || y >= px.GetLength(1)) continue;
                        var c = px[x, y];
                        var over = Math.Max(c.R - Ceiling(shot.Page.R, card.R), Math.Max(c.G - Ceiling(shot.Page.G, card.G), c.B - Ceiling(shot.Page.B, card.B)));
                        if (over > 0) { rims++; rimWorst = Math.Max(rimWorst, over); }
                    }
                }
                if (rims > 0) problems.Add($"{shot.Tag} {name} corner ({(sx < 0 ? "left" : "right")} {(sy > 0 ? "bottom" : "top")}): a light rim on the curve, {rims} samples up to {rimWorst:0.0} lighter than the card and the page");
            }
            // (2) The bottom edge, between the corners: rows 1..2 px inside vs rows 4..7 px inside.
            double Row(double inset)
            {
                var y = (int)Math.Floor(bottom - inset);
                double sum = 0; var n = 0;
                for (var x = (int)Math.Ceiling(left + r + 2); x < (int)Math.Floor(right - r - 2); x++) { sum += Luma(px[x, y]); n++; }
                return n == 0 ? 0 : sum / n;
            }
            var edge = Math.Max(Row(1.5 * shot.Scale), Row(2.5 * shot.Scale));
            var inner = Enumerable.Range(4, 4).Select(i => Row(i * shot.Scale)).Average();
            if (edge > inner + 4) problems.Add($"{shot.Tag} {name} bottom edge: a band {edge - inner:0.0} lighter than the art just above it ({edge:0.0} vs {inner:0.0})");
        }
        return problems;
    }

    private static IEnumerable<(double, string)> Runs() =>
        from scale in new[] { 1.0, 1.25, 1.5 }
        from theme in new[] { Noctis.App.ThemeGray, Noctis.App.ThemeLight }
        select (scale, theme);

    /// <summary>One-colour covers: a near-white one (the worst under a dark scrim) and a red one.</summary>
    private static Func<string, string?> FlatCovers()
    {
        var dir = Path.Combine(Path.GetTempPath(), "noctis-home-corners-flat");
        Directory.CreateDirectory(dir);
        string Write(string name, Color c)
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) return path;
            using var bmp = new WriteableBitmap(new PixelSize(64, 64), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);
            using (var fb = bmp.Lock())
            {
                var row = new byte[64 * 4];
                for (var x = 0; x < 64; x++) { row[x * 4] = c.B; row[x * 4 + 1] = c.G; row[x * 4 + 2] = c.R; row[x * 4 + 3] = 255; }
                for (var y = 0; y < 64; y++) System.Runtime.InteropServices.Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, row.Length);
            }
            bmp.Save(path);
            return path;
        }
        var white = Write("white.png", Color.FromRgb(0xF2, 0xF2, 0xF2));
        var red = Write("red.png", Color.FromRgb(0xE0, 0x30, 0x30));
        return name => name.StartsWith("cv_") ? white : red;
    }

    private static void Save(Shot shot, string dir)
    {
        Directory.CreateDirectory(dir);
        shot.Frame.Save(Path.Combine(dir, shot.Tag + ".png"));
        File.WriteAllLines(Path.Combine(dir, shot.Tag + ".txt"),
            shot.Cards.Select(c => FormattableString.Invariant($"{c.Key} {c.Value.X} {c.Value.Y} {c.Value.Width} {c.Value.Height} {shot.Scale}")));
    }

    [AvaloniaFact]
    public void HighlightsCards_CornersAndBottomEdge_AreClean_AtEveryScale_AtRestAndUnderThePointer()
    {
        if (!HeadlessTestApp.RealRendering) return;
        var dir = Environment.GetEnvironmentVariable("NOCTIS_HOME_CORNERS_DIR");
        var problems = new List<string>();
        foreach (var shot in Render(FlatCovers(), Runs()))
        {
            if (!string.IsNullOrEmpty(dir)) Save(shot, Path.Combine(dir, "flat"));
            problems.AddRange(Defects(shot, rim: true));
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>The mockup's real covers and portraits, for the eye (crops) and the two checks a cover's own
    /// detail cannot fool: the page outside the corners, no band along the bottom edge.</summary>
    [AvaloniaFact]
    public void HighlightsCards_WithRealCovers_SaveFrames_AndKeepThePageOutsideTheCorners()
    {
        var art = Environment.GetEnvironmentVariable("NOCTIS_HOME_SHOTS_ART");
        var dir = Environment.GetEnvironmentVariable("NOCTIS_HOME_CORNERS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(art) || !Directory.Exists(art) || string.IsNullOrEmpty(dir)) return;
        var problems = new List<string>();
        foreach (var shot in Render(name => Path.Combine(art, name), Runs()))
        {
            Save(shot, dir);
            problems.AddRange(Defects(shot, rim: false));
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
