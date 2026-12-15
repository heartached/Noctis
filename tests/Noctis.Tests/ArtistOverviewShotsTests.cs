using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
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
/// Owner 11-30: pictures of the artist page's Overview top row (Top Songs | Latest Release |
/// About) across window widths, song counts, missing data, long names, Interface Size,
/// German and a right-to-left artist. Real rendering only: NOCTIS_TEST_SKIA=1 and
/// NOCTIS_ARTIST_SHOTS_DIR set; NOCTIS_ARTIST_SHOTS_TAG prefixes the files ("before", "after"),
/// NOCTIS_ARTIST_SHOTS_ONLY narrows to the scenes whose name contains it.
/// </summary>
public class ArtistOverviewShotsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "artist-overview-shots-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ITestOutputHelper _o;

    public ArtistOverviewShotsTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_root);
        UiScale.Install();
    }

    public void Dispose()
    {
        UiScale.SetFactor(1.0);
        Loc.Instance.SetCulture("en");
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>The page's left edge in the real window at 100 %: the sidebar rail and the page inset
    /// (measured on the lead's 1890 px shot, Top Songs' title at x 118 = page + 32).</summary>
    internal const int SidebarInset = 86;

    internal static void EnsureAppStyles()
    {
        var app = Application.Current!;
        try { FontManager.Current.AddFontCollection(new Avalonia.Fonts.Inter.InterFontCollection()); }
        catch (ArgumentException) { }
        if (!app.Resources.TryGetResource("HeartFillIcon", null, out _))
            app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        if (!app.Styles.OfType<StyleInclude>().Any(s => s.Source?.ToString().Contains("Noctis.UI/Assets/Styles.axaml") == true))
        {
            app.Resources["InterSemiBold"] = new FontFamily("avares://Noctis.UI/Assets/Fonts/Inter-SemiBold.ttf#Inter SemiBold");
            app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
        }
    }

    internal static void Pump(int ms)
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

    internal static string Art(string dir, string name, SKColor a, SKColor b)
    {
        var path = Path.Combine(dir, name + ".png");
        if (File.Exists(path)) return path;
        using var bmp = new SKBitmap(400, 400);
        using (var canvas = new SKCanvas(bmp))
        using (var paint = new SKPaint())
        {
            paint.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(400, 400), new[] { a, b }, SKShaderTileMode.Clamp);
            canvas.DrawRect(0, 0, 400, 400, paint);
            paint.Shader = null;
            paint.Color = new SKColor(255, 255, 255, 60);
            canvas.DrawCircle(250, 150, 90, paint);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        using (var fs = File.Create(path)) data.SaveTo(fs);
        return path;
    }

    internal sealed record Scene(
        string Name, int WindowWidth = 1890, int Songs = 5, bool Latest = true, string About = "full",
        bool LongTitle = false, bool LongArtist = false, string Culture = "en", double Scale = 1.0,
        bool Light = false, bool Rtl = false);

    internal const string Bio =
        "Gracie Madigan Abrams is an American singer and songwriter. She signed with Interscope Records in 2019 and " +
        "gained recognition after releasing her debut extended play, Minor (2020), and its follow-up, This Is What It " +
        "Feels Like (2021), alongside various singles including \"I Miss You, I'm Sorry\". Abrams released her debut " +
        "studio album, Good Riddance, in February 2023, and opened for Taylor Swift's Eras Tour later that year. Her " +
        "second album, The Secret of Us, followed in June 2024 and became her first number one in the United Kingdom.";

    internal const string PersianBio =
        "محسن چاوشی خواننده، آهنگساز و تنظیم‌کننده ایرانی است. او از اواخر دهه هشتاد شمسی با انتشار آلبوم‌های مستقل " +
        "شناخته شد و ترانه‌هایش بر اشعار مولانا و شاعران معاصر استوار است. آلبوم‌های او بارها در صدر فهرست‌های فروش قرار گرفته‌اند.";

    internal static ArtistInfo FullAbout(bool persian = false) => new()
    {
        Name = "x", Found = true, Type = "Person",
        BeginArea = persian ? "Khorramshahr" : "Los Angeles", Country = persian ? "IR" : "US",
        Begin = "1999-09-07",
        Genres = new List<string> { "pop", "folk pop", "bedroom pop", "singer-songwriter" },
        Bio = persian ? PersianBio : Bio, BioSource = "Wikipedia",
        Links = new List<ArtistLink>
        {
            new() { Kind = "spotify", Url = "https://open.spotify.com/artist/x" },
            new() { Kind = "applemusic", Url = "https://music.apple.com/artist/x" },
            new() { Kind = "youtube", Url = "https://youtube.com/x" },
            new() { Kind = "soundcloud", Url = "https://soundcloud.com/x" },
            new() { Kind = "instagram", Url = "https://instagram.com/x" },
            new() { Kind = "x", Url = "https://x.com/x" },
            new() { Kind = "website", Url = "https://example.com" },
        },
    };

    internal static (ArtistDetailView View, Window Win, ArtistDetailViewModel Vm) Mount(Scene s, string artDir)
    {
        var artist = s.LongArtist ? "Gracie Abrams and the Extraordinarily Long Named Orchestra of Los Angeles"
            : s.Rtl ? "محسن چاوشی" : "Gracie Abrams";
        var lib = new FakeLibraryService();
        var titles = new[] { "Best", "I know it won't work", "Full machine", "Amelie", "Difficult", "Close To You", "Risk" };
        var albums = new List<Album>();
        Album MakeAlbum(string name, int year, int month, int day, int tracks, int firstPlay, string art, bool single = false)
        {
            var id = Guid.NewGuid();
            var album = new Album { Id = id, Name = name, Artist = artist, Year = year, Tracks = new List<Track>(), ArtworkPath = art };
            for (var i = 0; i < tracks; i++)
            {
                album.Tracks.Add(new Track
                {
                    Id = Guid.NewGuid(), Title = i < titles.Length ? titles[(i + firstPlay) % titles.Length] : $"{name} {i + 1}",
                    Artist = artist, AlbumArtist = artist, Album = name, AlbumId = id, TrackNumber = i + 1, DiscNumber = 1,
                    Year = year, ReleaseDate = $"{year:0000}-{month:00}-{day:00}",
                    Duration = TimeSpan.FromSeconds(213 + i * 17), PlayCount = 40 - firstPlay - i,
                    Genre = "Pop", AlbumArtworkPath = art, FilePath = $"C:/music/{name}/{i + 1}.flac",
                });
            }
            album.TrackCount = tracks;
            return album;
        }
        var older = Art(artDir, "older", new SKColor(60, 70, 90), new SKColor(150, 120, 100));
        var newest = Art(artDir, "newest", new SKColor(170, 40, 60), new SKColor(40, 30, 50));
        // s.Songs songs by the artist in all (Top Songs lists up to five): two on the latest
        // release, the rest on an older album.
        var onLatest = s.Latest ? Math.Min(2, s.Songs) : 0;
        if (s.Songs - onLatest > 0)
            albums.Add(MakeAlbum("Good Riddance", 2023, 2, 24, s.Songs - onLatest, 0, older));
        if (s.Latest)
            albums.Add(MakeAlbum(s.LongTitle ? "Daughter from Hell (The Extended Deluxe Edition With Bonus Tracks and Live Recordings)" : "Daughter from Hell",
                2026, 5, 14, onLatest, s.Songs - onLatest, newest));
        ((List<Album>)lib.Albums).AddRange(albums);
        lib.TrackList.AddRange(albums.SelectMany(a => a.Tracks!));

        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel(artist, lib, player);
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window
        {
            Width = s.WindowWidth - SidebarInset, Height = 1300, Content = view,
            RequestedThemeVariant = s.Light ? ThemeVariant.Light : ThemeVariant.Dark,
            Background = new SolidColorBrush(Color.Parse(s.Light ? "#F4F4F6" : "#141414")),
            FontFamily = new FontFamily("fonts:Inter#Inter"),
        };
        win.Show();
        Pump(300);
        switch (s.About)
        {
            case "full": vm.About = FullAbout(s.Rtl); break;
            case "nobio": { var a = FullAbout(); a.Bio = ""; vm.About = a; break; }
            case "bare": vm.About = new ArtistInfo { Name = "x", Found = false }; break;
            case "loading": vm.About = null; vm.IsAboutLoading = true; break;
        }
        if (s.About != "loading") vm.IsAboutLoading = false;
        if (!s.Latest) vm.LatestRelease = null;
        Pump(400);
        return (view, win, vm);
    }

    internal static IEnumerable<Scene> Scenes()
    {
        foreach (var w in new[] { 860, 1100, 1265, 1500, 1890, 2560 })
            yield return new Scene($"w{w}-s5", WindowWidth: w);
        foreach (var n in new[] { 3, 1 })
            foreach (var w in new[] { 1265, 1890 })
                yield return new Scene($"w{w}-s{n}", WindowWidth: w, Songs: n);
        yield return new Scene("w1890-s2", Songs: 2);
        yield return new Scene("w1890-s4", Songs: 4);
        yield return new Scene("w1890-nolatest", Latest: false);
        yield return new Scene("w1265-nolatest", WindowWidth: 1265, Latest: false);
        yield return new Scene("w860-s3", WindowWidth: 860, Songs: 3);
        yield return new Scene("w1890-loading", About: "loading");
        yield return new Scene("w1890-nobio", About: "nobio");
        yield return new Scene("w1890-bare", About: "bare");
        yield return new Scene("w1890-longnames", LongTitle: true, LongArtist: true);
        yield return new Scene("w1265-longnames", WindowWidth: 1265, LongTitle: true, LongArtist: true);
        yield return new Scene("w1890-ui80", Scale: 0.8);
        yield return new Scene("w1890-ui125", Scale: 1.25);
        yield return new Scene("w1890-de", Culture: "de");
        yield return new Scene("w1265-de", WindowWidth: 1265, Culture: "de");
        yield return new Scene("w1890-rtl", Culture: "ar", Rtl: true);
        yield return new Scene("w1890-light", Light: true);
    }

    [AvaloniaFact]
    public void Overview_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_ARTIST_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var tag = Environment.GetEnvironmentVariable("NOCTIS_ARTIST_SHOTS_TAG") ?? "shot";
        var only = Environment.GetEnvironmentVariable("NOCTIS_ARTIST_SHOTS_ONLY");
        Directory.CreateDirectory(dir);
        EnsureAppStyles();

        foreach (var scene in Scenes())
        {
            if (!string.IsNullOrEmpty(only) && !scene.Name.Contains(only, StringComparison.Ordinal)) continue;
            Loc.Instance.SetCulture(scene.Culture);
            UiScale.SetFactor(scene.Scale);
            var (view, win, _) = Mount(scene, _root);
            try
            {
                var row = view.FindControl<Grid>("OverviewTopRow")!;
                var top = row.TranslatePoint(new Point(0, 0), win)!.Value;
                var bottom = row.TranslatePoint(new Point(0, row.Bounds.Height), win)!.Value;
                var full = Path.Combine(dir, $"_{tag}-{scene.Name}-full.png");
                win.CaptureRenderedFrame()!.Save(full);
                var path = Path.Combine(dir, $"{tag}-{scene.Name}.png");
                Crop(full, path, new SKRectI(0, (int)top.Y - 70, int.MaxValue, (int)bottom.Y + 50));
                File.Delete(full);
                _o.WriteLine($"{path}  row {row.Bounds.Width:0}x{row.Bounds.Height:0} stacked={row.Classes.Contains("stacked")}");
                foreach (var line in Describe(view, win)) _o.WriteLine("  " + line);
            }
            finally
            {
                win.Close();
                UiScale.SetFactor(1.0);
            }
        }
    }

    /// <summary>Edges of the row's parts in window coordinates, for the report.</summary>
    internal static IEnumerable<string> Describe(ArtistDetailView view, Window win)
    {
        string R(Visual? v)
        {
            if (v is null || !v.IsEffectivelyVisible) return "hidden";
            var a = v.TranslatePoint(new Point(0, 0), win)!.Value;
            return $"x {a.X:0}..{a.X + v.Bounds.Width:0} y {a.Y:0}..{a.Y + v.Bounds.Height:0}";
        }
        var row = view.FindControl<Grid>("OverviewTopRow")!;
        var titles = row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("section-title") && t.IsEffectivelyVisible).ToList();
        foreach (var t in titles) yield return $"title '{t.Text}': {R(t)}";
        var rows = row.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("song-row")).ToList();
        if (rows.Count > 0) yield return $"rows {rows.Count}: first {R(rows[0])}, last {R(rows[^1])}";
        var cover = row.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("latest-cover"));
        yield return $"cover: {R(cover)}";
        var stats = row.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("library-stat") && b.IsEffectivelyVisible).ToList();
        if (stats.Count > 0) yield return $"tiles: first {R(stats[0])}, last {R(stats[^1])}";
        var about = row.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("about-card"));
        yield return $"about card: {R(about)}";
    }

    internal static void Crop(string src, string dst, SKRectI rect)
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
