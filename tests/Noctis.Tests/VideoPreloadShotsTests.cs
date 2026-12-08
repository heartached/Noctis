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
/// Settings › Lyrics › Lyrics background: the Lyrics Background Video row with Pause Video With
/// Playback and Preload Video Into Memory under it (12-08), dark and light. Only runs with real
/// rendering (NOCTIS_TEST_SKIA=1) and NOCTIS_PRELOAD_SHOTS_DIR set.
/// </summary>
public class VideoPreloadShotsTests
{
    private readonly ITestOutputHelper _o;
    public VideoPreloadShotsTests(ITestOutputHelper o) => _o = o;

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
    public async Task LyricsBackgroundVideoRow_SavePngs(string theme)
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_PRELOAD_SHOTS_DIR");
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
            vm.SelectedSettingsTab = SettingsViewModel.TabLyrics;
            vm.LyricsBackgroundPreloadsVideo = true;
            Pump(1200);
            var button = view.GetVisualDescendants().OfType<Button>().First(b => b.Name == "LyricsBackgroundVideoButton");
            var row = button.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"));
            var sv = view.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "SettingsScrollViewer");
            var y = row.TranslatePoint(new Point(0, 0), window)!.Value.Y;
            if (y > 200) sv.Offset = new Vector(0, sv.Offset.Y + y - 200);
            Pump(800);
            var origin = row.TranslatePoint(new Point(0, 0), window)!.Value;
            var full = Path.Combine(dir, $"_{theme}-full.png");
            window.CaptureRenderedFrame()!.Save(full);
            var path = Path.Combine(dir, $"Preload Video Into Memory ({theme}).png");
            Crop(full, path, new SKRectI((int)origin.X - 14, (int)origin.Y - 14,
                (int)(origin.X + row.Bounds.Width) + 14, (int)(origin.Y + row.Bounds.Height) + 14));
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
