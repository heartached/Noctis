using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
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
/// Discord 12-15 on the artist page: Artist Logos (main source and fallback, fanart.tv and
/// TheAudioDB beside Apple Music), Artist Picture (circle or full width) and Artist Page Colour.
/// The services' answers are the recorded ones (ArtistArtServiceTests); images are made here.
/// Pictures of the page: NOCTIS_TEST_SKIA=1 and NOCTIS_ARTIST_ART_SHOTS_DIR set.
/// </summary>
public class ArtistArtPageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "artistartpage-" + Guid.NewGuid().ToString("N"));
    private readonly PersistenceService _persistence;
    private readonly ITestOutputHelper _out;
    private static readonly Color DarkPage = Color.Parse("#252525");
    private static readonly Color LightPage = Color.Parse("#F5F5F5");

    public ArtistArtPageTests(ITestOutputHelper output)
    {
        _out = output;
        _persistence = new PersistenceService(_dir);
    }

    public void Dispose()
    {
        UiScale.SetFactor(1.0);
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ── Images ──

    private string Image(string name, int width, int height, SKColor ground, SKColor mark, bool png = false, bool transparent = false)
    {
        var path = Path.Combine(_dir, "img", name + (png ? ".png" : ".jpg"));
        if (File.Exists(path)) return path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        using (var paint = new SKPaint { IsAntialias = true })
        {
            canvas.Clear(transparent ? SKColors.Transparent : ground);
            if (!transparent)
            {
                paint.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width, height),
                    new[] { ground, new SKColor((byte)(ground.Red / 2), (byte)(ground.Green / 2), (byte)(ground.Blue / 2)) }, SKShaderTileMode.Clamp);
                canvas.DrawRect(0, 0, width, height, paint);
                paint.Shader = null;
            }
            paint.Color = mark;
            if (transparent)
            {
                // A lettering: three heavy bars on a clear ground.
                for (var i = 0; i < 3; i++)
                    canvas.DrawRoundRect(new SKRect(width * (0.05f + i * 0.32f), height * 0.2f, width * (0.3f + i * 0.32f), height * 0.8f), 18, 18, paint);
            }
            else
            {
                // A head and shoulders in the upper part, as a portrait has them.
                canvas.DrawCircle(width / 2f, height * 0.3f, Math.Min(width, height) * 0.14f, paint);
                canvas.DrawOval(new SKRect(width * 0.25f, height * 0.48f, width * 0.75f, height * 1.1f), paint);
            }
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, 90);
        using (var fs = File.Create(path)) data.SaveTo(fs);
        return path;
    }

    private byte[] WhiteLogo => File.ReadAllBytes(Image("logo-white", 800, 310, SKColors.Transparent, SKColors.White, png: true, transparent: true));
    private byte[] Background => File.ReadAllBytes(Image("background", 1920, 1080, new SKColor(40, 90, 140), new SKColor(230, 200, 170)));

    // ── The services, recorded ──

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Urls) Urls.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(respond(request));
        }
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ArtistArt", name));

    private Handler Services() => new(r =>
    {
        var url = r.RequestUri!.AbsoluteUri;
        HttpResponseMessage Json(string f) => new(HttpStatusCode.OK) { Content = new StringContent(Fixture(f), Encoding.UTF8, "application/json") };
        if (url.StartsWith(ArtistArtService.MusicBrainzUrl)) return Json("musicbrainz-george-michael.json");
        if (url.StartsWith(ArtistArtService.FanartUrl)) return Json("fanart-george-michael.json");
        if (url.StartsWith(ArtistArtService.TheAudioDbUrl)) return Json(url.Contains("search.php") ? "theaudiodb-george-michael-search.json" : "theaudiodb-george-michael-mbid.json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(r.RequestUri.AbsolutePath.EndsWith(".png") ? WhiteLogo : Background) };
    });

    private async Task<SettingsViewModel> SettingsAsync(Action<AppSettings>? change = null)
    {
        var s = new AppSettings { EnableAnimatedCovers = true, ArtistVideos = false, FanartApiKey = "user-fanart-key", TheAudioDbApiKey = "user-adb-key" };
        change?.Invoke(s);
        await _persistence.SaveSettingsAsync(s);
        var settings = new SettingsViewModel(_persistence, new FakeLibraryService(), new FakeHistoryLog());
        await settings.LoadAsync();
        return settings;
    }

    private async Task<(ArtistDetailViewModel Page, Handler Handler)> OpenAsync(SettingsViewModel settings, Color? surface = null, string? picture = null)
    {
        var handler = Services();
        var service = new ArtistArtService(new HttpClient(handler), Path.Combine(_dir, "artist_art"), settings.ArtistArtKeys,
            musicBrainzSpacing: TimeSpan.Zero);
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, _persistence, new FakeAnimatedCoverService());
        var page = new ArtistDetailViewModel("George Michael", lib, player, settings: settings);
        // Apple Music: the artist matched, his page without a logo or a wide image.
        var apple = AppleArtistFake.Create(_persistence, Path.Combine(_dir, "apple"),
            pageLookup: (_, _, _) => Task.FromResult<(bool, AppleArtistPage?)>((true, new AppleArtistPage(null, null, null))));
        page.ArtistVideoFetcherProvider = () => apple;
        page.ArtistArtServiceProvider = () => service;
        page.HeroSurfaceColor = surface ?? DarkPage;
        if (picture != null) page.ImagePath = picture;
        page.StartArtistVideo();
        page.StartExternalWide();
        await page.ArtistLogoTask;
        await page.ArtistArtTask;
        await page.PicturePixelsTask;
        Dispatcher.UIThread.RunJobs();
        return (page, handler);
    }

    // ── Artist Logos ──

    [AvaloniaFact]
    public async Task Default_AppleMusicAndNoFallback_AsksNoOtherService()
    {
        var settings = await SettingsAsync();
        Assert.Equal(ArtistArtSources.Apple, settings.ArtistLogoSource);
        Assert.Equal(ArtistArtSources.None, settings.ArtistLogoFallback);
        var (page, handler) = await OpenAsync(settings);
        Assert.Empty(handler.Urls);
        Assert.False(page.HasArtistLogo);
        Assert.Null(page.ExternalWidePath);
        Assert.False(page.HasHeroBand);
    }

    [AvaloniaFact]
    public async Task Fallback_Fanart_GivesTheLogoAndTheWideImage_WhereAppleHasNone_WithItsCredit()
    {
        var settings = await SettingsAsync(s => s.ArtistLogoFallback = ArtistArtSources.Fanart);
        var (page, handler) = await OpenAsync(settings);
        Assert.True(page.HasArtistLogo);
        Assert.Contains(Path.Combine("artist_art", "fanart"), page.ArtistLogoPath);
        Assert.Equal("ffffff", page.ArtistLogoColor);
        Assert.Null(page.ArtistLogoTint); // white on the dark page reads as it is
        Assert.Equal("From fanart.tv", page.HeroArtCredit);
        Assert.NotNull(page.ExternalWidePath);
        Assert.True(page.HasHeroBand);
        Assert.Equal(page.ExternalWidePath, page.HeroBandPath);
        Assert.Equal(1920.0 / 1080, page.HeroBandAspect, 3);
        Assert.False(page.IsHeroBandPicture);
        // The user's key went as client_key; the name was asked of MusicBrainz once.
        Assert.Contains(handler.Urls, u => u.StartsWith(ArtistArtService.FanartUrl) && u.Contains("client_key=user-fanart-key"));
        Assert.Single(handler.Urls, u => u.StartsWith(ArtistArtService.MusicBrainzUrl));

        // Apple's own wide image wins over it.
        page.HeroWidePath = Image("apple-wide", 2048, 1024, new SKColor(120, 30, 40), SKColors.White);
        Assert.Equal(page.HeroWidePath, page.HeroBandPath);
        Assert.Null(page.ExternalWidePath);
    }

    [AvaloniaFact]
    public async Task TheAudioDbsWhiteLogo_OnALightPage_LeavesTheName_FanartsIsDrawnDark()
    {
        // TheAudioDB's terms: logos "as is". One that does not read leaves the name.
        var adb = await SettingsAsync(s => s.ArtistLogoSource = ArtistArtSources.TheAudioDb);
        var (page, _) = await OpenAsync(adb, LightPage);
        Assert.NotNull(page.ArtistLogoPath);
        Assert.False(page.HasArtistLogo);
        Assert.Equal("From TheAudioDB", page.HeroArtCredit);
        page.HeroSurfaceColor = DarkPage;
        Assert.True(page.HasArtistLogo);
        Assert.Null(page.ArtistLogoTint);

        var fanart = await SettingsAsync(s => s.ArtistLogoSource = ArtistArtSources.Fanart);
        var (other, _) = await OpenAsync(fanart, LightPage);
        Assert.True(other.HasArtistLogo);
        Assert.Equal(ArtistDetailViewModel.LogoInkOnLight, other.ArtistLogoTint);
    }

    [AvaloniaFact]
    public async Task MainSourceOff_NoLogo_NoRequest()
    {
        var settings = await SettingsAsync(s => { s.ArtistLogoSource = ArtistArtSources.None; s.ArtistLogoFallback = ArtistArtSources.None; });
        var (page, handler) = await OpenAsync(settings);
        Assert.False(page.HasArtistLogo);
        Assert.Empty(handler.Urls);
    }

    [AvaloniaFact]
    public async Task WithoutAKey_TheKeyedServiceIsNotAsked()
    {
        var settings = await SettingsAsync(s => { s.ArtistLogoFallback = ArtistArtSources.Fanart; s.FanartApiKey = ""; });
        var (page, handler) = await OpenAsync(settings);
        Assert.False(page.HasArtistLogo);
        Assert.Empty(handler.Urls);
    }

    // ── Artist Picture ──

    [AvaloniaFact]
    public async Task FullWidth_ABigPicture_CoversTheHeader_ASmallOneKeepsTheCircle()
    {
        var big = Image("big", 1800, 1800, new SKColor(150, 110, 90), new SKColor(250, 230, 210));
        var settings = await SettingsAsync(s => s.ArtistPictureStyle = ArtistPictureStyles.FullWidth);
        var (page, _) = await OpenAsync(settings, picture: big);
        Assert.True(page.ShowsPictureFullWidth);
        Assert.Equal(big, page.HeroBandPath);
        Assert.True(page.IsHeroBandPicture);
        Assert.Equal(1, page.HeroBandAspect, 3);

        // Wider than 1.6x the picture on screen: the circle, never a blur.
        page.HeroBandDeviceWidth = 1800 * ArtistDetailViewModel.FullWidthMaxUpscale + 1;
        Assert.False(page.HasHeroBand);
        page.HeroBandDeviceWidth = 2800; // a 1400 px band at 200 %
        Assert.True(page.HasHeroBand);

        // Deezer's 1000 px picture stays a circle.
        page.ImagePath = Image("small", 1000, 1000, new SKColor(90, 110, 150), SKColors.White);
        await page.PicturePixelsTask;
        Assert.False(page.HasHeroBand);

        // Circle (the default): never across the header.
        page.ImagePath = big;
        await page.PicturePixelsTask;
        Assert.True(page.HasHeroBand);
        settings.ArtistPictureStyle = ArtistPictureStyles.Circle;
        Dispatcher.UIThread.RunJobs();
        Assert.False(page.HasHeroBand);
    }

    [Theory]
    [InlineData(1800, 1800, 0, true)]
    [InlineData(1800, 1800, 2880, true)]
    [InlineData(1800, 1800, 2881, false)]
    [InlineData(1199, 1800, 0, false)]
    [InlineData(2400, 500, 0, false)] // a strip, not a picture
    public void PictureCoversBand_Rule(int w, int h, double band, bool covers)
        => Assert.Equal(covers, ArtistDetailViewModel.PictureCoversBand(w, h, band));

    // ── Artist Page Colour ──

    [Theory]
    [InlineData("#252525", "#FFFFFF", "#E8D9B0")] // Gray, a pale picture
    [InlineData("#252525", "#FFFFFF", "#7A1020")] // Gray, a deep red one
    [InlineData("#0B0B0B", "#FFFFFF", "#2050C0")] // Midnight-like, blue
    [InlineData("#FFFFFF", "#111111", "#102040")] // Light, a dark picture
    [InlineData("#FFFFFF", "#111111", "#F0D020")] // Light, yellow
    [InlineData("#E9DFC9", "#2A2118", "#3060A0")] // a beige custom theme
    public void PageTint_TheThemesTextStillReads(string page, string text, string edge)
    {
        var themePage = Color.Parse(page);
        var ink = Color.Parse(text);
        var tinted = ArtistDetailViewModel.ArtistPageTint(Color.Parse(edge), themePage, ink);
        var bar = Math.Min(ArtistDetailViewModel.PageTintMinTextContrast, ThemeDerivation.ContrastRatio(ink, themePage));
        Assert.True(ThemeDerivation.ContrastRatio(ink, tinted) >= bar, $"{tinted} under {text}");
        _out.WriteLine($"{page} + {edge} -> {tinted} (contrast {ThemeDerivation.ContrastRatio(ink, tinted):0.0})");
    }

    [Fact]
    public void PageTint_APalePictureOnADarkTheme_StaysDark_TheAccentReads()
    {
        var tinted = ArtistDetailViewModel.ArtistPageTint(Color.Parse("#D8D4DC"), Colors.Black, Colors.White);
        Assert.NotEqual(Colors.Black, tinted);
        Assert.True(ThemeDerivation.ContrastRatio(Colors.White, tinted) >= ArtistDetailViewModel.PageTintMinTextContrastDark);
        Assert.True(ThemeDerivation.ContrastRatio(Color.Parse("#E74856"), tinted) >= 2.8, tinted.ToString());
    }

    [Fact]
    public void PageTint_ADeepColourOnADarkTheme_TintsVisibly()
    {
        var tinted = ArtistDetailViewModel.ArtistPageTint(Color.Parse("#7A1020"), DarkPage, Colors.White);
        Assert.NotEqual(DarkPage, tinted);
        Assert.Equal(AlbumTintPalette.PageColor(Color.Parse("#7A1020"), DarkPage, ArtistDetailViewModel.PageTintMaxStrength), tinted);
    }

    [AvaloniaFact]
    public async Task PageTintEdge_FollowsTheSwitch()
    {
        // On by default since 12-17 (design A).
        Assert.True(new AppSettings().ArtistPageTintEnabled);
        var settings = await SettingsAsync(s => s.ArtistPageTintEnabled = false);
        var (page, _) = await OpenAsync(settings);
        page.HeroEdgeColor = Color.Parse("#7A1020");
        Assert.Null(page.PageTintEdge);
        var changed = new List<string?>();
        page.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        settings.ArtistPageTintEnabled = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(Color.Parse("#7A1020"), page.PageTintEdge);
        Assert.Contains(nameof(ArtistDetailViewModel.PageTintEdge), changed);
    }

    /// <summary>Live 12-16: SZA's page went green (her round picture) under a blue header.</summary>
    [AvaloniaFact]
    public async Task PageTintEdge_IsTheWideHeaderImages_NotTheRoundPictures()
    {
        var settings = await SettingsAsync(s => s.ArtistPageTintEnabled = true);
        var (page, _) = await OpenAsync(settings);
        page.HeroEdgeColor = Color.Parse("#207030");
        Assert.Equal(Color.Parse("#207030"), page.PageTintEdge);
        page.HeroWidePath = Image("blue-wide", 2048, 1024, new SKColor(20, 40, 160), new SKColor(20, 40, 160));
        for (var i = 0; i < 200 && page.PageTintEdge is null; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
        var edge = page.PageTintEdge!.Value;
        Assert.True(edge.B > edge.G + 60 && edge.B > edge.R + 60, edge.ToString());
        page.HeroWidePath = null;
        Assert.Equal(Color.Parse("#207030"), page.PageTintEdge);
    }

    /// <summary>Owner 12-16: with Liquid Glass (or Smoke) on, Artist Page Colour did nothing (the
    /// page stayed 18,18,18 under a bright blue picture): a see-through page kept its own colour.
    /// Now a wash over the glass turns the theme's page into the tint and keeps it see-through.</summary>
    [Theory]
    [InlineData("#000000")] // Liquid Glass on Dark: the theme colour at 35 percent
    [InlineData("#992A2D38")] // Smoke
    [InlineData("#F5F5F5")] // Liquid Glass on Light
    public void PageTint_OnASeeThroughPage_TheWashOverTheThemeColourGivesTheTint(string themePage)
    {
        var raw = Color.Parse(themePage);
        var page = Color.FromRgb(raw.R, raw.G, raw.B);
        foreach (var edge in new[] { Color.Parse("#2050C0"), Color.Parse("#7A1020"), Color.Parse("#E8D9B0") })
        {
            var text = ThemeDerivation.IsDarkSurface(page) ? Colors.White : Color.Parse("#111111");
            var tint = ArtistDetailViewModel.ArtistPageTint(edge, page, text, glass: true);
            var wash = ArtistDetailViewModel.ArtistPageWash(tint, page);
            var a = wash.A / 255.0;
            Assert.Equal(Math.Round(255 * ArtistDetailViewModel.PageTintMostStrength(page, glass: true) / 100.0), wash.A);
            Assert.True(wash.A < 255);
            int Over(byte under, byte over) => (int)Math.Round(under * (1 - a) + over * a);
            Assert.InRange(Over(page.R, wash.R) - tint.R, -1, 1);
            Assert.InRange(Over(page.G, wash.G) - tint.G, -1, 1);
            Assert.InRange(Over(page.B, wash.B) - tint.B, -1, 1);
        }
    }

    /// <summary>With the round picture's colours behind the page (12-17, design A) the header paints
    /// nothing of its own, and the mouse wheel did nothing over its empty parts: the scroll viewer
    /// had no background, so nothing was there to take it.</summary>
    [AvaloniaFact]
    public async Task RoundPicturePage_TheWheelScrolls_OverItsEmptyParts()
    {
        var settings = await SettingsAsync(s => s.ArtistPageTintEnabled = true);
        var (page, _) = await OpenAsync(settings, picture: Image("round-wheel", 400, 400, new SKColor(40, 90, 160), new SKColor(200, 60, 40)));
        var view = new ArtistDetailView { DataContext = page };
        var win = new Window { Width = 1000, Height = 330, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
        win.Resources["AppMainBackground"] = new SolidColorBrush(DarkPage);
        try
        {
            win.Show();
            var behind = view.FindControl<Image>("PageBackdrop")!;
            for (var i = 0; i < 200 && !behind.IsVisible; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
            Assert.True(behind.IsVisible);
            win.UpdateLayout();
            var sv = view.FindControl<ScrollViewer>("PageScrollViewer")!;
            Assert.True(sv.Extent.Height > sv.Viewport.Height + 60, $"{sv.Extent} in {sv.Viewport}");
            win.MouseMove(new Point(60, 150));
            win.MouseWheel(new Point(60, 150), new Vector(0, -2));
            await Task.Delay(300);
            Dispatcher.UIThread.RunJobs();
            Assert.True(sv.Offset.Y > 0, "the page did not scroll");
        }
        finally
        {
            win.Close();
            page.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PageTint_LiquidGlass_WashesTheGlass_OpaqueThemesUnchanged(bool glass)
    {
        var settings = await SettingsAsync(s => s.ArtistPageTintEnabled = true);
        var (page, _) = await OpenAsync(settings);
        var view = new ArtistDetailView { DataContext = page };
        var win = new Window { Width = 1280, Height = 900, Content = view, RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark };
        page.HeroArtPath = null; // the page's colour alone, no picture behind it
        var theme = Color.Parse("#121212");
        win.Resources["AppMainBackground"] = glass ? new SolidColorBrush(theme, 0.35) : new SolidColorBrush(theme);
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var sv = view.FindControl<Avalonia.Controls.ScrollViewer>("PageScrollViewer")!;
            var fade = view.FindControl<Border>("HeroPageFade")!;
            var after = view.FindControl<Border>("HeroAfterFade")!;
            Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(sv.Background).Color.A);
            page.HeroEdgeColor = Color.Parse("#2050C0");
            Dispatcher.UIThread.RunJobs();

            var tint = ArtistDetailViewModel.ArtistPageTint(Color.Parse("#2050C0"), theme, Colors.White, glass);
            Assert.NotEqual(theme, tint);
            // The hero always ends in the tint, opaque.
            var fadeBrush = Assert.IsType<LinearGradientBrush>(fade.Background);
            Assert.Equal(tint, fadeBrush.GradientStops[^1].Color);
            var wash = Assert.IsAssignableFrom<ISolidColorBrush>(sv.Background);
            if (glass)
            {
                // The glass stays: the wash is see-through, the page's own brush keeps its 35 percent.
                Assert.Equal(ArtistDetailViewModel.ArtistPageWash(tint, theme), wash.Color);
                Assert.True(wash.Color.A < 255);
                var pageBrush = Assert.IsAssignableFrom<ISolidColorBrush>(view.PageBrush());
                Assert.Equal(0.35, pageBrush.Opacity, 3);
                // Under the hero the tint fades out into the washed glass, without an edge.
                var afterBrush = Assert.IsType<LinearGradientBrush>(after.Background);
                Assert.Equal(tint, afterBrush.GradientStops[0].Color);
                Assert.Equal(0, afterBrush.GradientStops[^1].Color.A);
            }
            else
            {
                Assert.Equal(tint, wash.Color);
                Assert.Null(after.Background);
            }

            settings.ArtistPageTintEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(sv.Background).Color.A);
            Assert.Equal(theme, Assert.IsType<LinearGradientBrush>(fade.Background).GradientStops[^1].Color);
        }
        finally
        {
            win.Close();
            page.Dispose();
        }
    }

    // ── Settings ──

    [AvaloniaFact]
    public async Task Settings_SaveNormaliseAndProtectTheKeys()
    {
        var settings = await SettingsAsync(s => { s.ArtistLogoSource = "FANART"; s.ArtistLogoFallback = "zz"; s.ArtistPictureStyle = "full"; });
        Assert.Equal(ArtistArtSources.Fanart, settings.ArtistLogoSource);
        Assert.Equal(ArtistArtSources.None, settings.ArtistLogoFallback);
        Assert.True(settings.ShowsFanartKey);
        Assert.False(settings.ShowsTheAudioDbKey);
        Assert.Equal(new[] { "Apple Music", "fanart.tv", "TheAudioDB", "Off" }, settings.ArtistLogoSourceOptions.Select(o => o.Label));
        Assert.Equal(new[] { "None", "Apple Music", "fanart.tv", "TheAudioDB" }, settings.ArtistLogoFallbackOptions.Select(o => o.Label));
        Assert.Same(settings.ArtistPictureStyleOptions[1], settings.SelectedArtistPictureStyleOption);

        settings.SelectedArtistLogoFallbackOption = settings.ArtistLogoFallbackOptions[3];
        settings.SelectedArtistLogoFallbackOption = null; // a ComboBox rebuilding its items
        settings.ArtistPageTintEnabled = true;
        await settings.SaveAsync();
        var saved = await _persistence.LoadSettingsAsync();
        Assert.Equal(ArtistArtSources.TheAudioDb, saved.ArtistLogoFallback);
        Assert.True(saved.ArtistPageTintEnabled);
        Assert.Equal("user-fanart-key", saved.FanartApiKey);
        Assert.Equal("user-adb-key", saved.TheAudioDbApiKey);
        if (OperatingSystem.IsWindows())
        {
            var json = await File.ReadAllTextAsync(Path.Combine(_dir, "settings.json"));
            Assert.DoesNotContain("user-fanart-key", json);
            Assert.DoesNotContain("user-adb-key", json);
        }
        // The keys the page asks with: the user's as the personal fanart.tv key.
        Assert.Equal("user-fanart-key", settings.ArtistArtKeys().FanartClientKey);
        Assert.Equal("user-adb-key", settings.ArtistArtKeys().TheAudioDbKey);
    }

    [Fact]
    public void Sources_Order()
    {
        Assert.Equal(new[] { "apple" }, ArtistArtSources.Order(null, null));
        Assert.Equal(new[] { "fanart", "apple" }, ArtistArtSources.Order("fanart", "apple"));
        Assert.Equal(new[] { "fanart" }, ArtistArtSources.Order("fanart", "fanart"));
        Assert.Empty(ArtistArtSources.Order("none", "none"));
        Assert.Equal(new[] { "theaudiodb" }, ArtistArtSources.Order("none", "theaudiodb"));
    }

    [Theory]
    [InlineData("ccb8f30e-4d71-40c4-8b1d-846dafe73e2c", "ccb8f30e-4d71-40c4-8b1d-846dafe73e2c")]
    [InlineData("ccb8f30e-4d71-40c4-8b1d-846dafe73e2c/24e1b53c-3085-4581-8472-0b0088d2508c", null)]
    [InlineData("not-an-id", null)]
    [InlineData("", null)]
    public void TagIds_OneIdOnly(string value, string? expected) => Assert.Equal(expected, ArtistTagIds.Single(value));

    // ── Pictures ──

    private sealed record Shot(string Name, int Width, bool Light = false, double Scale = 1, string Style = ArtistPictureStyles.Circle,
        string Fallback = ArtistArtSources.None, bool Tint = false, string Picture = "big");

    private static IEnumerable<Shot> Shots()
    {
        foreach (var w in new[] { 1100, 1890, 2560 })
        {
            yield return new Shot($"circle-w{w}", w);
            yield return new Shot($"full-w{w}", w, Style: ArtistPictureStyles.FullWidth);
            yield return new Shot($"fanart-w{w}", w, Fallback: ArtistArtSources.Fanart);
            yield return new Shot($"tint-w{w}", w, Tint: true);
        }
        yield return new Shot("full-w1890-light", 1890, Light: true, Style: ArtistPictureStyles.FullWidth);
        yield return new Shot("fanart-w1890-light", 1890, Light: true, Fallback: ArtistArtSources.Fanart);
        yield return new Shot("adb-w1890-light", 1890, Light: true, Fallback: ArtistArtSources.TheAudioDb);
        yield return new Shot("tint-w1890-light", 1890, Light: true, Tint: true);
        yield return new Shot("tint-pale-w1890", 1890, Tint: true, Picture: "pale");
        yield return new Shot("tint-pale-w1890-light", 1890, Light: true, Tint: true, Picture: "pale");
        yield return new Shot("full-w1890-ui200", 1890, Scale: 2, Style: ArtistPictureStyles.FullWidth);
        yield return new Shot("full-w2560-ui200", 2560, Scale: 2, Style: ArtistPictureStyles.FullWidth);
        yield return new Shot("fanart-w1890-ui200", 1890, Scale: 2, Fallback: ArtistArtSources.Fanart);
        yield return new Shot("tint-w1890-ui200-light", 1890, Light: true, Scale: 2, Tint: true);
        yield return new Shot("full-small-w1890", 1890, Style: ArtistPictureStyles.FullWidth, Picture: "small");
    }

    [AvaloniaFact]
    public async Task ArtistArt_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_ARTIST_ART_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var only = Environment.GetEnvironmentVariable("NOCTIS_ARTIST_ART_SHOTS_ONLY");
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        UiScale.Install();
        var pictures = new Dictionary<string, string>
        {
            ["big"] = Image("big", 1800, 1800, new SKColor(150, 70, 60), new SKColor(245, 215, 190)),
            ["pale"] = Image("pale", 1800, 1800, new SKColor(235, 225, 200), new SKColor(120, 90, 70)),
            ["small"] = Image("small", 1000, 1000, new SKColor(60, 90, 150), new SKColor(230, 230, 240)),
        };
        foreach (var shot in Shots())
        {
            if (!string.IsNullOrEmpty(only) && !shot.Name.Contains(only, StringComparison.Ordinal)) continue;
            var settings = await SettingsAsync(s =>
            {
                s.ArtistPictureStyle = shot.Style;
                s.ArtistLogoFallback = shot.Fallback;
                s.ArtistPageTintEnabled = shot.Tint;
            });
            UiScale.SetFactor(shot.Scale);
            var (page, _) = await OpenAsync(settings, shot.Light ? LightPage : DarkPage, pictures[shot.Picture]);
            var view = new ArtistDetailView { DataContext = page };
            var win = new Window
            {
                Width = shot.Width - ArtistOverviewShotsTests.SidebarInset, Height = 1100, Content = view,
                RequestedThemeVariant = shot.Light ? ThemeVariant.Light : ThemeVariant.Dark,
                Background = new SolidColorBrush(Color.Parse(shot.Light ? "#F4F4F6" : "#141414")),
                FontFamily = new FontFamily("fonts:Inter#Inter"),
            };
            try
            {
                win.Show();
                ArtistOverviewShotsTests.Pump(500);
                await page.PicturePixelsTask;
                ArtistOverviewShotsTests.Pump(700);
                var path = Path.Combine(dir, $"{shot.Name}.png");
                win.CaptureRenderedFrame()!.Save(path);
                _out.WriteLine($"{path} band={page.HeroBandPath != null} picture={page.IsHeroBandPicture} logo={page.HasArtistLogo} " +
                    $"tint={page.PageTintEdge} device={page.HeroBandDeviceWidth} credit={page.HeroArtCredit}");
            }
            finally
            {
                win.Close();
                page.Dispose();
                UiScale.SetFactor(1.0);
            }
        }
    }
}
