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
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Explicit only: real Skia renders of Home design E (owner 12-18) with a seeded library, to
/// compare with the mockup. Runs when NOCTIS_TEST_SKIA=1, NOCTIS_HOME_SHOTS_DIR names the
/// output folder and NOCTIS_HOME_SHOTS_ART the mockup's img folder (its covers and portraits);
/// NOCTIS_HOME_SHOTS_ONLY keeps the shots whose tag holds it.
/// Drawn with the app's fonts (Inter, the bundled Vazirmatn for Persian and Arabic) and its
/// TextBlock direction rule; also Liquid Glass in the main window on Ink, Persian and Arabic,
/// and the page at the minimum window (780) with the sidebar open and as a rail.
/// </summary>
[Collection("Localization")] // switches Loc.Instance's language
public class HomeDesignEShotsTests
{
    private readonly ITestOutputHelper _o;
    public HomeDesignEShotsTests(ITestOutputHelper o) => _o = o;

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

    [AvaloniaFact]
    public void Shots_HomeDesignE()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_HOME_SHOTS_DIR");
        var art = Environment.GetEnvironmentVariable("NOCTIS_HOME_SHOTS_ART");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(art)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        // App.axaml's TextBlock rule (the test app does not load App.axaml): a Persian or Arabic
        // text reads from the right.
        var app0 = Application.Current!;
        if (!app0.Styles.OfType<Style>().Any(st => st.Setters.OfType<Setter>().Any(x => x.Property == Noctis.Controls.AutoTextDirection.IsEnabledProperty)))
        {
            app0.Styles.Add(new Style(x => x.OfType<TextBlock>()) { Setters = { new Setter(Noctis.Controls.AutoTextDirection.IsEnabledProperty, true) } });
            app0.Styles.Add(new Style(x => x.OfType<Avalonia.Controls.Primitives.AccessText>()) { Setters = { new Setter(Noctis.Controls.AutoTextDirection.IsEnabledProperty, true) } });
        }
        PersianLyricsFontTests.WithFontManager(
            PersianLyricsFontTests.SkiaFontManager(Noctis.Helpers.ScriptFonts.Options()),
            () => Render(dir, art));
    }

    private void Render(string dir, string art)
    {
        try { FontManager.Current.AddFontCollection(new Avalonia.Fonts.Inter.InterFontCollection()); }
        catch (ArgumentException) { }
        string Img(string name) => Path.Combine(art, name);

        var host = Application.Current!;
        var oldVariant = host.RequestedThemeVariant;
        var app = new Noctis.App { ThemeHost = host };
        try
        {
            app.SetAccent("#E5484D");
            app.SetTheme(Noctis.App.ThemeGray);

            var lib = new FakeLibraryService();
            var log = new FakeHistoryLog();
            var now = DateTime.UtcNow;
            Track Add(string title, string artist, string album, string cover, int plays, bool e = false, int seconds = 200, double addedDaysAgo = 60)
            {
                var existing = lib.Albums.FirstOrDefault(a => a.Name == album);
                var albumId = existing?.Id ?? Guid.NewGuid();
                var t = new Track
                {
                    Id = Guid.NewGuid(), Title = title, Artist = artist, AlbumArtist = artist.Split(',')[0].Trim(), Album = album,
                    AlbumId = albumId, Duration = TimeSpan.FromSeconds(seconds), PlayCount = plays, IsExplicit = e,
                    AlbumArtworkPath = Img(cover), FilePath = $"C:/m/{album}/{title}.mp3", DateAdded = now.AddDays(-addedDaysAgo),
                    TrackNumber = (existing?.Tracks.Count ?? 0) + 1, Year = 2020,
                };
                if (existing == null)
                {
                    existing = new Album { Id = albumId, Name = album, Artist = t.AlbumArtist, Year = 2020, ArtworkPath = Img(cover) };
                    ((List<Album>)lib.Albums).Add(existing);
                }
                existing.Tracks.Add(t);
                lib.TrackList.Add(t);
                return t;
            }

            var respuesta = Add("Respuesta", "6ix9ine, Lenier", "Respuesta - Single", "cv_respuesta.jpg", 1, true, 220);
            var tattle = new[]
            {
                Add("GOOBA", "6ix9ine", "TattleTales", "tattletales.jpg", 11, true, 132),
                Add("TROLLZ", "6ix9ine, Nicki Minaj", "TattleTales", "tattletales.jpg", 8, true, 202),
                Add("YAYA", "6ix9ine", "TattleTales", "tattletales.jpg", 6, true, 149),
            };
            var others = new List<Track>
            {
                Add("It's 4AM", "Juice Thekidd", "It's 4AM - Single", "s_its4am.png", 41, false, 217),
                Add("Skate", "Silk Sonic, Bruno Mars, Anderson .Paak", "An Evening With Silk Sonic", "ar_silksonic.jpg", 35, false, 203),
                Add("Janice STFU", "Drake", "ICEMAN", "cv_iceman.jpg", 23, true, 237, addedDaysAgo: 0.1),
                Add("Put On A Smile", "Silk Sonic, Bruno Mars, Anderson .Paak", "An Evening With Silk Sonic", "ar_silksonic.jpg", 12, false, 255),
                Add("Actually Romantic", "Taylor Swift", "The Life of a Showgirl", "s_romantic.png", 10, false, 42),
                Add("Lucid Dreams", "Juice WRLD", "Goodbye & Good Riddance", "c10.jpg", 9, true, 239),
                Add("Robbery", "Juice WRLD", "Death Race for Love", "c12.jpg", 8, true, 240),
                Add("Bandit", "Juice WRLD, YoungBoy Never Broke Again", "Bandit - Single", "c15.jpg", 7, true, 189),
                Add("Thriller", "Michael Jackson", "Thriller", "cv_thriller.jpg", 6, false, 357),
                Add("Bori", "6ix9ine, Lenier", "Bori - Single", "cv_bori.jpg", 3, true, 171),
                Add("Tutu (Sped Up)", "10X, 6ix9ine", "Tutu (Sped Up) - Single", "cv_tutu.jpg", 2, true, 120),
                Add("Mean It", "Gracie Abrams", "Mean It - Single", "cv_meanit.jpg", 5, false, 204),
                Add("SHAKA LAKA (feat. Kodak Black)", "6ix9ine, Yailin la Mas Viral", "SHAKA LAKA - Single", "cv_shakalaka.jpg", 2, true, 190),
                Add("La Baby", "6ix9ine, La Perversa", "La Baby - Single", "cv_lababy.jpg", 2, true, 180),
                Add("HOY COBRÉ", "Bad Bunny", "DeBÍ TiRAR MáS FOToS", "s_hoycobre.png", 4, true, 162),
                Add("Sunflower", "Post Malone, Swae Lee", "Spider-Man: Into the Spider-Verse", "c11.jpg", 4, false, 158),
            };
            foreach (var (name, pic) in new[] { ("6ix9ine", "face.jpg"), ("Bad Bunny", "ar_badbunny.jpg"), ("Juice WRLD", "a_juice.jpg"),
                         ("Taylor Swift", "ar_taylor.jpg"), ("Silk Sonic", "ar_silksonic.jpg"), ("Drake", "a_drake.jpg"), ("Juice Thekidd", "") })
                lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = name, ImagePath = pic.Length > 0 ? Img(pic) : null });

            // This week: TattleTales most. The log is oldest first; Last Played reads it backwards.
            var week = new List<(Track, DateTime)>();
            for (var i = 0; i < 18; i++) week.Add((tattle[i % 3], now.AddHours(-(i * 7 + 30))));
            var order = new[] { "Sunflower", "Bandit", "La Baby", "Thriller", "SHAKA LAKA (feat. Kodak Black)", "Mean It", "Tutu (Sped Up)", "Bori", "Lucid Dreams", "Janice STFU" };
            for (var i = 0; i < order.Length; i++) week.Add((others.First(t => t.Title == order[i]), now.AddHours(-(order.Length - i) - 1)));
            week.Add((respuesta, now.AddMinutes(-20)));
            foreach (var (t, at) in week.OrderBy(x => x.Item2)) log.Seed(t, at);

            foreach (var (t, days) in new[] { (others[11], 0.5), (others[5], 2.0), (others[8], 3.0), (others[9], 4.0), (others[10], 5.0), (others[12], 6.0) })
            {
                t.IsFavorite = true;
                t.FavoritedAt = now.AddDays(-days);
            }

            var persistence = new TestPersistenceService();
            var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
            // The song left off on, loaded at 1:52 of 3:40.
            player.Duration = respuesta.Duration;
            player.Position = TimeSpan.FromSeconds(112);
            player.PositionFraction = 112.0 / 220;
            player.PositionText = "1:52";
            player.DurationText = "3:40";
            player.CurrentTrack = respuesta;

            // (window width, height, tag, theme, language, glass: the main window with Liquid Glass
            // over the theme's own tint or over a white desktop;
            // a page width under 780 is the page beside the sidebar at the minimum window: 780
            // less 76 for the rail, 236 for the sidebar open at 220, 376 at its widest).
            foreach (var (w, h, tag, variant, culture, glass) in new[]
                     {
                         (1920.0, 1080.0, "1920", Noctis.App.ThemeGray, "en", ""),
                         (1920.0, 2600.0, "1920tall", Noctis.App.ThemeGray, "en", ""),
                         (2560.0, 2600.0, "2560tall", Noctis.App.ThemeGray, "en", ""),
                         (1280.0, 2700.0, "1280tall", Noctis.App.ThemeGray, "en", ""),
                         (1920.0, 2600.0, "1920light", Noctis.App.ThemeLight, "en", ""),
                         (1920.0, 2600.0, "1920ink-glass", Noctis.App.ThemeInk, "en", "theme"),
                         // A white, a mid-grey and a dark desktop behind the glass (12-18: the
                         // material's own luminosity and tint layers over it, as on screen).
                         (1920.0, 2600.0, "1920ink-glass-white-desktop", Noctis.App.ThemeInk, "en", "white"),
                         (1920.0, 2600.0, "1920ink-glass-grey-desktop", Noctis.App.ThemeInk, "en", "grey"),
                         (1920.0, 2600.0, "1920ink-glass-dark-desktop", Noctis.App.ThemeInk, "en", "dark"),
                         (1920.0, 2600.0, "1920gray-glass-white-desktop", Noctis.App.ThemeGray, "en", "white"),
                         (1920.0, 2600.0, "1920light-glass-white-desktop", Noctis.App.ThemeLight, "en", "white"),
                         (1920.0, 2600.0, "1920light-glass-dark-desktop", Noctis.App.ThemeLight, "en", "dark"),
                         (1920.0, 2600.0, "1920fa", Noctis.App.ThemeGray, "fa", ""),
                         (1920.0, 2600.0, "1920ar", Noctis.App.ThemeGray, "ar", ""),
                         (704.0, 2900.0, "780-rail", Noctis.App.ThemeGray, "en", ""),
                         (544.0, 2900.0, "780-sidebar", Noctis.App.ThemeGray, "en", ""),
                         (404.0, 2900.0, "780-widest-sidebar", Noctis.App.ThemeGray, "en", ""),
                         (404.0, 2900.0, "780-widest-sidebar-de", Noctis.App.ThemeGray, "de", ""),
                         (404.0, 2900.0, "780-widest-sidebar-ru", Noctis.App.ThemeGray, "ru", ""),
                         (404.0, 2900.0, "780-widest-sidebar-tr", Noctis.App.ThemeGray, "tr", ""),
                         (404.0, 2900.0, "780-widest-sidebar-ar", Noctis.App.ThemeGray, "ar", ""),
                         (544.0, 2900.0, "780-sidebar-fa", Noctis.App.ThemeGray, "fa", ""),
                     })
            {
                // NOCTIS_HOME_SHOTS_ONLY: only the shots whose tag holds it (e.g. "780-widest").
                if (Environment.GetEnvironmentVariable("NOCTIS_HOME_SHOTS_ONLY") is { Length: > 0 } only && !tag.Contains(only)) continue;
                app.SetTheme(variant);
                Loc.Instance.SetCulture(culture);
                var home = new HomeViewModel(player, lib, new SidebarViewModel(persistence, lib), playHistory: log);
                Wait(home.RefreshAsync());
                var view = new HomeView { DataContext = home };
                Window window;
                if (glass.Length > 0)
                {
                    var main = new MainWindow { Width = w, Height = h };
                    main.FindControl<ContentControl>("PageHost")!.Content = view;
                    window = main;
                }
                else
                {
                    var surface = new Border { Child = view };
                    surface.Bind(Border.BackgroundProperty, surface.GetResourceObservable("AppMainBackground"));
                    window = new Window { Width = w, Height = h, Content = surface };
                }
                window.RequestedThemeVariant = variant == Noctis.App.ThemeLight ? ThemeVariant.Light : ThemeVariant.Dark;
                window.Show();
                if (glass.Length > 0)
                {
                    ApplyLiquidGlass((MainWindow)window, true);
                    // The headless window has no desktop behind it: the acrylic's opaque fallback
                    // stands in for everything under the content grid, composited as on screen:
                    // the desktop, the window's background (the theme's colour at 35 %), then the
                    // material's luminosity and tint layers (the 1.8 render dropped those two and
                    // painted the acrylic plain white, much lighter than the real glass).
                    if (glass != "theme")
                    {
                        var acrylic = window.FindControl<ExperimentalAcrylicBorder>("LiquidGlassAcrylic")!;
                        var real = (ExperimentalAcrylicMaterial)acrylic.Material!;
                        var desk = glass switch { "white" => Colors.White, "grey" => Color.FromRgb(128, 128, 128), _ => Color.FromRgb(16, 16, 16) };
                        var under = GlassUnderContent(desk, real);
                        acrylic.Material = new ExperimentalAcrylicMaterial
                        {
                            TintColor = under, TintOpacity = 1, MaterialOpacity = 1, FallbackColor = under,
                        };
                    }
                }
                Pump(600);
                // The colour pass decodes covers off the UI thread.
                Pump(900);
                var path = Path.Combine(dir, $"home-e-{tag}.png");
                var frame = window.CaptureRenderedFrame()!;
                frame.Save(path);
                _o.WriteLine(path);
                if (glass.Length > 0)
                {
                    // The page's own surface beside the shelves (its left margin), and its
                    // secondary text (the foreground at the page's 0.62 and 0.5) over it.
                    var at = view.TranslatePoint(new Point(10, 300), window)!.Value;
                    var bg = PixelAt(frame, (int)at.X, (int)at.Y);
                    var fg = view.TryFindResource("SystemControlForegroundBaseHighBrush", view.ActualThemeVariant, out var f) && f is ISolidColorBrush fb ? fb.Color : Colors.White;
                    _o.WriteLine($"  page {bg}: secondary 0.62 {Contrast(Over(bg, fg, 0.62), bg):0.00}:1, 0.5 {Contrast(Over(bg, fg, 0.5), bg):0.00}:1");
                }
                if (glass.Length > 0) ApplyLiquidGlass((MainWindow)window, false);
                window.Close();
                home.Dispose();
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

    /// <summary>What the content grid sits on with Liquid Glass over <paramref name="desk"/>:
    /// the window's background (the theme's colour at 35 %), then the material's luminosity and
    /// tint layers as Avalonia paints them.</summary>
    internal static Color GlassUnderContent(Color desk, ExperimentalAcrylicMaterial material)
    {
        var m = (IExperimentalAcrylicMaterial)material;
        var c = Over(desk, material.TintColor, 0.35);
        c = Over(c, m.MaterialColor, m.MaterialColor.A / 255.0);
        return Over(c, m.TintColor, m.TintColor.A / 255.0);
    }

    internal static Color Over(Color under, Color top, double alpha) => Color.FromRgb(
        (byte)Math.Round(under.R * (1 - alpha) + top.R * alpha),
        (byte)Math.Round(under.G * (1 - alpha) + top.G * alpha),
        (byte)Math.Round(under.B * (1 - alpha) + top.B * alpha));

    private static double Lin(double c) { c /= 255; return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }

    private static double Luminance(Color c) => 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);

    internal static double Contrast(Color a, Color b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static Color PixelAt(Avalonia.Media.Imaging.Bitmap bitmap, int x, int y)
    {
        var px = new byte[4];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(px, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { bitmap.CopyPixels(new PixelRect(x, y, 1, 1), handle.AddrOfPinnedObject(), 4, 4); }
        finally { handle.Free(); }
        return Color.FromRgb(px[2], px[1], px[0]); // BGRA
    }

    private static void ApplyLiquidGlass(MainWindow w, bool on) =>
        typeof(MainWindow).GetMethod("ApplyLiquidGlass", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(w, new object[] { on });
}
