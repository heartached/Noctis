using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-30 ("revamp the statistics page so it's cleaner, organized and easier to read"):
/// pictures of the Settings › Statistics tab and the full Statistics page, rendered from the
/// real views with seeded libraries (one like the owner's, an empty one, a huge one), in the
/// app's themes, widths, languages and interface sizes. Real Skia only: runs with
/// NOCTIS_TEST_SKIA=1 and NOCTIS_STATS_SHOTS_DIR set; NOCTIS_STATS_SHOTS_SET names the set
/// ("before" or "after", the file prefix). Never sent anywhere.
/// </summary>
public class StatisticsRevampShotsTests
{
    private readonly ITestOutputHelper _o;
    public StatisticsRevampShotsTests(ITestOutputHelper o) => _o = o;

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

    private static void Wait(System.Threading.Tasks.Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(2);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(task.IsCompleted, "refresh never finished");
    }

    // ── Seeded libraries ──

    internal sealed record Seed(FakeLibraryService Library, PlayHistoryEvent[] Events, int Playlists);

    private static readonly string[] First = { "Juniper", "Mara", "Sol", "Ada", "Kiro", "Lena", "Theo", "Nova", "Iris", "Felix", "Rhea", "Oskar", "Lyra", "Milo", "Esme" };
    private static readonly string[] Last = { "Vale", "Lune", "Arden", "Mercer", "Hart", "Quill", "Sato", "Reyes", "Okafor", "Lindqvist", "Moreau", "Kane" };
    private static readonly string[] Words = { "Midnight", "Glass", "Hours", "Northbound", "Velvet", "Static", "Hollow", "Pines", "Harbor", "Neon", "Paper", "Moons", "Golden", "Echo", "Summer", "Rain", "Silver", "Lines", "Quiet", "Fires" };

    private static string ArtDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "noctis-stats-revamp-art");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A soft two-colour gradient square: a stand-in cover or portrait.</summary>
    private static string Art(int i)
    {
        var path = Path.Combine(ArtDir(), $"art{i}.png");
        if (File.Exists(path)) return path;
        using var bmp = new SKBitmap(160, 160);
        using (var canvas = new SKCanvas(bmp))
        {
            var a = SKColor.FromHsv(i * 47 % 360, 55, 80);
            var b = SKColor.FromHsv((i * 47 + 60) % 360, 70, 45);
            using var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(160, 160), new[] { a, b }, SKShaderTileMode.Clamp) };
            canvas.DrawRect(0, 0, 160, 160, paint);
            using var dot = new SKPaint { Color = new SKColor(255, 255, 255, 60), IsAntialias = true };
            canvas.DrawCircle(110, 50, 26, dot);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        using (var fs = File.Create(path)) data.SaveTo(fs);
        return path;
    }

    /// <summary>
    /// <paramref name="songs"/> tracks over <paramref name="albumCount"/> albums by
    /// <paramref name="artistCount"/> artists, and <paramref name="plays"/> logged plays spread
    /// over <paramref name="days"/> days, weighted toward a few favourites.
    /// </summary>
    internal static Seed Build(int songs, int albumCount, int artistCount, int hiRes, int lossy, int liked,
        int plays, int days, int playlists, bool longNames = false, bool persian = false)
    {
        var rng = new Random(11);
        var lib = new FakeLibraryService();
        var albums = (List<Album>)lib.Albums;
        string ArtistName(int a)
        {
            if (longNames && a == 0) return "Orchestre Philharmonique de Radio France & Chœur de Radio France";
            if (longNames && a == 1) return "Die Fantastischen Vier und das Babelsberger Filmorchester";
            if (persian && a < 4) return new[] { "محسن چاوشی", "گوگوش", "همایون شجریان", "سیاوش قمیشی" }[a];
            var n = $"{First[a % First.Length]} {Last[(a / First.Length + a) % Last.Length]}";
            return a < First.Length * Last.Length ? n : $"{n} {a}";
        }
        for (var a = 0; a < artistCount; a++)
            lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = ArtistName(a), ImagePath = a < 40 && a % 5 != 3 ? Art(100 + a) : null });
        for (var al = 0; al < albumCount; al++)
        {
            var artist = lib.ArtistList[al % artistCount].Name;
            var name = longNames && al == 0
                ? "Symphonie fantastique, Op. 14 / Lélio, ou Le retour à la vie (Live at the Philharmonie de Paris) [Remastered 2024]"
                : persian && al == 1 ? "شهرزاد"
                : $"{Words[al % Words.Length]} {Words[(al * 7 + 3) % Words.Length]}{(al >= 400 ? $" {al}" : "")}";
            albums.Add(new Album { Id = Guid.NewGuid(), Name = name, Artist = artist, ArtworkPath = al < 300 && al % 6 != 4 ? Art(al % 60) : null });
        }
        for (var i = 0; i < songs; i++)
        {
            var album = albums[i % albumCount];
            var isLossy = i >= songs - lossy;
            var isHiRes = !isLossy && i < hiRes;
            var ext = isLossy ? (i % 3 == 0 ? "mp3" : i % 3 == 1 ? "m4a" : "opus") : (i % 50 == 7 ? "wav" : "flac");
            lib.TrackList.Add(new Track
            {
                Title = i == 0 && longNames ? "Rêverie – Passions (Allegro agitato e appassionato assai) – Live" : $"{Words[i % Words.Length]} {Words[(i * 3 + 1) % Words.Length]}",
                Artist = album.Artist, AlbumArtist = album.Artist, Album = album.Name, AlbumId = album.Id,
                Duration = TimeSpan.FromSeconds(150 + rng.Next(130)),
                FilePath = $"C:/m/{i}.{ext}",
                Codec = isLossy ? (ext == "mp3" ? "MPEG-1 Layer 3" : ext == "m4a" ? "AAC" : "Opus") : ext == "wav" ? "PCM" : "FLAC",
                SampleRate = isHiRes ? 96000 : 44100, BitsPerSample = isLossy ? 0 : isHiRes ? 24 : 16,
                IsFavorite = i < liked,
                AlbumArtworkPath = album.ArtworkPath,
            });
        }

        var now = DateTime.UtcNow;
        var events = new PlayHistoryEvent[plays];
        for (var i = 0; i < plays; i++)
        {
            var idx = (int)(Math.Pow(rng.NextDouble(), 4) * Math.Min(songs, 4000));
            var t = lib.TrackList[idx];
            var at = now.AddMinutes(-(plays - i) * (days * 24.0 * 60 / plays));
            events[i] = StatisticsNumbersTests.Play(t.Id, t.Title, t.Artist, at, skipped: rng.Next(10) == 0);
        }
        return new Seed(lib, events, playlists);
    }

    internal static Seed OwnerLike(bool persian = false) => Build(480, 97, 45, hiRes: 3, lossy: 5, liked: 0, plays: 3400, days: 160, playlists: 0, persian: persian);
    internal static Seed Empty() => Build(0, 0, 0, 0, 0, 0, 0, 1, 0);
    internal static Seed Huge() => Build(123_456, 9_876, 4_321, hiRes: 23_456, lossy: 43_210, liked: 8_765, plays: 60_000, days: 6 * 365, playlists: 312, longNames: true);

    // ── Rendering ──

    private sealed record Look(string Theme, double Scale = 1, string Culture = "en", bool Rtl = false);

    private void Capture(string dir, string name, Look look, double width, double height, Func<Control> build, Func<Control, Control>? crop, Action<Control>? ready = null)
    {
        var host = Application.Current!;
        var oldVariant = host.RequestedThemeVariant;
        var app = new Noctis.App { ThemeHost = host };
        var oldCulture = CultureInfo.CurrentCulture;
        var oldUi = CultureInfo.CurrentUICulture;
        try
        {
            app.SetAccent("#C2185B");
            app.SetTheme(look.Theme);
            var culture = CultureInfo.GetCultureInfo(look.Culture == "en" ? "en-US" : look.Culture == "de" ? "de-DE" : look.Culture);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
            Loc.Instance.SetCulture(look.Culture);

            var content = build();
            var surface = new Border { Child = content };
            surface.Bind(Border.BackgroundProperty, surface.GetResourceObservable("AppMainBackground"));
            Control root = look.Scale == 1 ? surface : new LayoutTransformControl { LayoutTransform = new ScaleTransform(look.Scale, look.Scale), Child = surface };
            var window = new Window
            {
                // Interface Size is a layout transform inside a window of the same size: the
                // content lays out in width / scale and is drawn scaled (UiScale).
                Width = width, Height = height * Math.Max(1, look.Scale), Content = root,
                FlowDirection = look.Rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            };
            window.Show();
            Pump(400);
            ready?.Invoke(content);
            Pump(900);
            var full = Path.Combine(dir, $"_{name}-full.png");
            window.CaptureRenderedFrame()!.Save(full);
            var path = Path.Combine(dir, $"{name}.png");
            if (crop == null)
            {
                File.Move(full, path, true);
            }
            else
            {
                var area = crop(content);
                var origin = area.TranslatePoint(new Point(0, 0), window)!.Value;
                var end = area.TranslatePoint(new Point(area.Bounds.Width, area.Bounds.Height), window)!.Value;
                var x0 = Math.Min(origin.X, end.X);
                var x1 = Math.Max(origin.X, end.X);
                Crop(full, path, new SKRectI((int)x0 - 16, (int)origin.Y - 16, (int)x1 + 16, (int)end.Y + 16));
                File.Delete(full);
                _o.WriteLine($"{name}: area {area.Bounds.Width:0}x{area.Bounds.Height:0} (layout units)");
            }
            _o.WriteLine(path);
            window.Close();
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            CultureInfo.CurrentCulture = oldCulture;
            CultureInfo.CurrentUICulture = oldUi;
            foreach (var layer in host.Resources.MergedDictionaries.OfType<Noctis.Helpers.ResourceLayer>().ToList())
                host.Resources.MergedDictionaries.Remove(layer);
            host.RequestedThemeVariant = oldVariant;
        }
    }

    private void SettingsShot(string dir, string name, Seed seed, Look look, double width = 1060)
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var persistence = new PersistenceService(root);
        Wait(persistence.SavePlaylistsAsync(Enumerable.Range(0, seed.Playlists).Select(i => new Playlist { Name = $"Mix {i}" }).ToList()));
        var vm = new SettingsViewModel(persistence, seed.Library, new StatisticsNumbersTests.History(seed.Events));
        Wait(vm.LoadAsync());
        Capture(dir, name, look, width, 2200,
            () => new SettingsView { DataContext = vm },
            v => v.GetVisualDescendants().OfType<Control>().First(c => c.Name == "StatisticsTabPanel"),
            _ =>
            {
                vm.SelectedSettingsTab = SettingsViewModel.TabStatistics;
                Pump(300);
                Wait(vm.RefreshLibraryStatsAsync());
                Wait(vm.RefreshPlaylistCountAsync());
            });
    }

    private void PageShot(string dir, string name, Seed seed, Look look, double width = 1400, double height = 1900)
    {
        // As in the app: the page reads the playlist count through the Settings view model
        // (playlists.json), so seed one with the case's playlists.
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var persistence = new PersistenceService(root);
        Wait(persistence.SavePlaylistsAsync(Enumerable.Range(0, seed.Playlists).Select(i => new Playlist { Name = $"Mix {i}" }).ToList()));
        var settings = new SettingsViewModel(persistence, seed.Library, new StatisticsNumbersTests.History(seed.Events));
        var vm = new StatisticsViewModel(seed.Library, new StatisticsNumbersTests.History(seed.Events), settings: settings);
        Capture(dir, name, look, width, height,
            () => new StatisticsView { DataContext = vm },
            null,
            _ => Wait(vm.RefreshAsync()));
    }

    [AvaloniaFact]
    public void Shots()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_STATS_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var set = Environment.GetEnvironmentVariable("NOCTIS_STATS_SHOTS_SET") is { Length: > 0 } s ? s : "after";
        var only = Environment.GetEnvironmentVariable("NOCTIS_STATS_SHOTS_ONLY");
        EnsureAppStyles();

        var owner = OwnerLike();
        var empty = Empty();
        var huge = Huge();
        bool Want(string n) => string.IsNullOrEmpty(only) || only.Split(',').Any(o => n.Contains(o, StringComparison.OrdinalIgnoreCase));

        foreach (var (theme, tag) in new[] { (Noctis.App.ThemeGray, "dark"), (Noctis.App.ThemeLight, "light") })
        {
            foreach (var (seed, label) in new[] { (owner, "owner"), (empty, "empty"), (huge, "huge") })
            {
                var n1 = $"{set}-settings-{label}-{tag}";
                if (Want(n1)) SettingsShot(dir, n1, seed, new Look(theme));
                var n2 = $"{set}-page-{label}-{tag}";
                if (Want(n2)) PageShot(dir, n2, seed, new Look(theme));
            }
        }

        if (set == "before") return;

        var dark = new Look(Noctis.App.ThemeGray);
        void S(string n, Action a) { if (Want(n)) a(); }
        S($"{set}-settings-owner-narrow", () => SettingsShot(dir, $"{set}-settings-owner-narrow", owner, dark, 900));
        S($"{set}-settings-owner-wide", () => SettingsShot(dir, $"{set}-settings-owner-wide", owner, dark, 1500));
        S($"{set}-settings-huge-narrow", () => SettingsShot(dir, $"{set}-settings-huge-narrow", huge, dark, 900));
        S($"{set}-page-owner-narrow", () => PageShot(dir, $"{set}-page-owner-narrow", owner, dark, 700, 2400));
        S($"{set}-page-owner-wide", () => PageShot(dir, $"{set}-page-owner-wide", owner, dark, 1890, 1500));
        S($"{set}-page-huge-narrow", () => PageShot(dir, $"{set}-page-huge-narrow", huge, dark, 700, 2400));
        S($"{set}-settings-huge-german", () => SettingsShot(dir, $"{set}-settings-huge-german", huge, dark with { Culture = "de" }));
        S($"{set}-page-huge-german", () => PageShot(dir, $"{set}-page-huge-german", huge, dark with { Culture = "de" }));
        S($"{set}-settings-huge-russian", () => SettingsShot(dir, $"{set}-settings-huge-russian", huge, dark with { Culture = "ru" }));
        S($"{set}-page-huge-russian", () => PageShot(dir, $"{set}-page-huge-russian", huge, dark with { Culture = "ru" }));
        S($"{set}-settings-german-narrow", () => SettingsShot(dir, $"{set}-settings-german-narrow", huge, dark with { Culture = "de" }, 900));
        var persian = OwnerLike(persian: true);
        S($"{set}-settings-rtl", () => SettingsShot(dir, $"{set}-settings-rtl", persian, dark with { Culture = "ar", Rtl = true }));
        S($"{set}-page-rtl", () => PageShot(dir, $"{set}-page-rtl", persian, dark with { Culture = "ar", Rtl = true }));
        S($"{set}-settings-scale80", () => SettingsShot(dir, $"{set}-settings-scale80", owner, dark with { Scale = 0.8 }));
        S($"{set}-settings-scale125", () => SettingsShot(dir, $"{set}-settings-scale125", owner, dark with { Scale = 1.25 }));
        S($"{set}-settings-scale150-huge", () => SettingsShot(dir, $"{set}-settings-scale150-huge", huge, dark with { Scale = 1.5 }));
        S($"{set}-page-scale80", () => PageShot(dir, $"{set}-page-scale80", owner, dark with { Scale = 0.8 }));
        S($"{set}-page-scale125", () => PageShot(dir, $"{set}-page-scale125", owner, dark with { Scale = 1.25 }, 1100, 2800));
        foreach (var theme in new[] { Noctis.App.ThemeInk, Noctis.App.ThemeMidnight, Noctis.App.ThemeSmoke, Noctis.App.ThemeDark })
        {
            S($"{set}-settings-theme-{theme.ToLowerInvariant()}", () => SettingsShot(dir, $"{set}-settings-theme-{theme.ToLowerInvariant()}", owner, new Look(theme)));
            S($"{set}-page-theme-{theme.ToLowerInvariant()}", () => PageShot(dir, $"{set}-page-theme-{theme.ToLowerInvariant()}", owner, new Look(theme)));
        }
    }

    /// <summary>GitHub #281: the Lossy songs list (the Songs list narrowed, Format and Bitrate
    /// shown, lowest bitrate first), dark and light, and one format's list.</summary>
    [AvaloniaFact]
    public void FormatListShots()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_STATS_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        EnsureAppStyles();
        var seed = OwnerLike();
        var rates = new[] { 320, 128, 96, 256, 192, 160, 64, 224 };
        var lossy = seed.Library.TrackList.Where(t => !t.IsLossless).ToList();
        for (var i = 0; i < 8; i++)
        {
            var t = seed.Library.TrackList[i * 7 + 20];
            t.FilePath = $"C:/m/extra{i}.{(i % 3 == 0 ? "mp3" : i % 3 == 1 ? "m4a" : "opus")}";
            t.Codec = i % 3 == 0 ? "MPEG-1 Layer 3" : i % 3 == 1 ? "AAC" : "Opus";
            t.BitsPerSample = 0;
        }
        lossy = seed.Library.TrackList.Where(t => !t.IsLossless).ToList();
        for (var i = 0; i < lossy.Count; i++) lossy[i].Bitrate = rates[i % rates.Length];
        foreach (var (theme, tag, scope) in new[]
                 {
                     (Noctis.App.ThemeGray, "lossy-dark", FormatSongsScope.Lossy),
                     (Noctis.App.ThemeLight, "lossy-light", FormatSongsScope.Lossy),
                     (Noctis.App.ThemeGray, "mp3-dark", FormatSongsScope.ForFormat("MP3")),
                 })
        {
            var persistence = new TestPersistenceService();
            var player = new PlayerViewModel(new FakeAudioPlayer(), seed.Library, persistence, new FakeAnimatedCoverService());
            var vm = new FormatSongsViewModel(scope, seed.Library, player, new SidebarViewModel(persistence, seed.Library), persistence);
            Capture(dir, $"format-list-{tag}", new Look(theme), 1400, 700,
                () => new LibrarySongsView { DataContext = vm }, null,
                _ => { vm.IsActive = true; Pump(600); });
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
