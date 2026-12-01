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
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Settings › Lyrics › Music videos with the 12-01 rows (Video quality, Pause while Noctis is in
/// the background, the sign-in's profile folder), at Interface Size 100 % and 200 %, dark theme.
/// Only runs with real rendering (NOCTIS_TEST_SKIA=1) and NOCTIS_MVCARD_SHOTS_DIR set.
/// </summary>
public class MusicVideoCardShotsTests
{
    private readonly ITestOutputHelper _o;
    public MusicVideoCardShotsTests(ITestOutputHelper o) => _o = o;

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

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public async Task MusicVideosCard_SavePngs(double scale)
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_MVCARD_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);

        EnsureAppStyles();
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        AccentTestHarness.WithAccent("#E74856", ThemeVariant.Dark, () =>
        {
            var view = new SettingsView { DataContext = vm };
            var window = new Window
            {
                Width = 1100 * scale, Height = 1500 * scale,
                Content = new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = view },
                RequestedThemeVariant = ThemeVariant.Dark,
                Background = new SolidColorBrush(Color.Parse("#141414")),
            };
            window.Show();
            Pump(300);
            vm.SelectedSettingsTab = SettingsViewModel.TabLyrics;
            vm.MusicVideoAutoFind = true;
            vm.MusicVideoUseBrowserCookies = true;
            vm.MusicVideoCookieBrowserName = "Chromium";
            vm.MusicVideoCookiesProfile = @"C:\Users\me\AppData\Local\imput\Helium\User Data\Default";
            vm.MusicVideoQuality = Noctis.Models.MusicVideoQualities.P1440;
            vm.SavedMusicVideosText = SettingsViewModel.SavedVideosLine(3, 412L * 1024 * 1024);
            Pump(1500);
            var combo = view.GetVisualDescendants().OfType<ComboBox>().First(c => c.Name == "MusicVideoQualityCombo");
            var card = combo.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-card"));
            card.BringIntoView();
            Pump(300);
            var sv = view.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "SettingsScrollViewer");
            var y = card.TranslatePoint(new Point(0, 0), window)!.Value.Y;
            if (y > 40 * scale) sv.Offset = new Vector(0, sv.Offset.Y + (y - 40 * scale) / scale);
            Pump(600);
            var origin = card.TranslatePoint(new Point(0, 0), window)!.Value;
            var size = card.Bounds.Size * scale;
            var full = Path.Combine(dir, $"_mv-{scale * 100:0}-full.png");
            window.CaptureRenderedFrame()!.Save(full);
            var path = Path.Combine(dir, $"music-videos-card-{scale * 100:0}.png");
            Crop(full, path, new SKRectI((int)origin.X - 14, (int)origin.Y - 14,
                (int)(origin.X + size.Width) + 14, (int)(origin.Y + size.Height) + 14));
            File.Delete(full);
            _o.WriteLine(path);
            window.Close();
        });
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
