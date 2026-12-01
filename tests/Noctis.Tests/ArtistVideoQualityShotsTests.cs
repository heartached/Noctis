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
/// Settings › Appearance › Artwork with the Artist Video Quality row under the Artist Videos
/// switch (open) and folded (switch off), in the dark and the light theme. Only runs with real
/// rendering (NOCTIS_TEST_SKIA=1) and NOCTIS_AVQ_SHOTS_DIR set.
/// </summary>
public class ArtistVideoQualityShotsTests
{
    private readonly ITestOutputHelper _o;
    public ArtistVideoQualityShotsTests(ITestOutputHelper o) => _o = o;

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
    [InlineData("dark")]
    [InlineData("light")]
    public async Task ArtworkCard_SavePngs(string theme)
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_AVQ_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);

        EnsureAppStyles();
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        var dark = theme == "dark";
        AccentTestHarness.WithAccent("#E74856", dark ? ThemeVariant.Dark : ThemeVariant.Light, () =>
        {
            var view = new SettingsView { DataContext = vm };
            var window = new Window
            {
                Width = 1100, Height = 1300, Content = view,
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
                Background = new SolidColorBrush(Color.Parse(dark ? "#141414" : "#F5F5F7")),
            };
            window.Show();
            Pump(300);
            vm.SelectedSettingsTab = SettingsViewModel.TabAppearance;
            Pump(300);

            void Shot(string name, bool artistVideos)
            {
                vm.EnableAnimatedCovers = true;
                vm.AnimatedArtworkAutoFetch = true;
                vm.ArtistVideos = artistVideos;
                vm.ArtistVideoQuality = Noctis.Models.ArtistVideoQualities.P1080;
                Pump(1200);
                var combo = view.GetVisualDescendants().OfType<ComboBox>().First(c => c.Name == "ArtistVideoQualityCombo");
                var card = combo.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-card"));
                card.BringIntoView();
                Pump(300);
                var sv = view.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "SettingsScrollViewer");
                var y = card.TranslatePoint(new Point(0, 0), window)!.Value.Y;
                if (y > 40) sv.Offset = new Vector(0, sv.Offset.Y + y - 40);
                Pump(500);
                var origin = card.TranslatePoint(new Point(0, 0), window)!.Value;
                var full = Path.Combine(dir, $"_{name}-full.png");
                window.CaptureRenderedFrame()!.Save(full);
                var path = Path.Combine(dir, $"{name}.png");
                Crop(full, path, new SKRectI((int)origin.X - 14, (int)origin.Y - 14,
                    (int)(origin.X + card.Bounds.Width) + 14, (int)(origin.Y + card.Bounds.Height) + 14));
                File.Delete(full);
                _o.WriteLine(path);
            }

            Shot($"artwork-{theme}-on", artistVideos: true);
            Shot($"artwork-{theme}-off", artistVideos: false);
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
