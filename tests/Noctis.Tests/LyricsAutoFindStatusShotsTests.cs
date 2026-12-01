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
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Lyrics;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #283: pictures of the status line under Settings ▸ Lyrics ▸ Find lyrics for the whole library in
/// each of its states (dark theme, English and German). Only runs with real rendering (NOCTIS_TEST_SKIA=1)
/// and NOCTIS_LYRICS_STATUS_SHOTS_DIR set.
/// </summary>
public class LyricsAutoFindStatusShotsTests
{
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

    [AvaloniaFact]
    public async Task StatusLine_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_LYRICS_STATUS_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        EnsureAppStyles();
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        var states = new (string Name, LyricsAutoFindStatus? Status)[]
        {
            ("starting", new(LyricsAutoFindState.Starting, 0, 0)),
            ("running", new(LyricsAutoFindState.Running, 1240, 52300)),
            ("scan", new(LyricsAutoFindState.WaitingForScan, 1240, 52300)),
            ("offline", new(LyricsAutoFindState.Offline, 1240, 52300)),
            ("uptodate", new(LyricsAutoFindState.UpToDate, 0, 0)),
            ("off", null),
        };
        try
        {
            AccentTestHarness.WithAccent("#E74856", ThemeVariant.Dark, () =>
            {
                var view = new SettingsView { DataContext = vm };
                var window = new Window
                {
                    Width = 1100, Height = 1300, Content = view,
                    RequestedThemeVariant = ThemeVariant.Dark,
                    Background = new SolidColorBrush(Color.Parse("#141414")),
                };
                window.Show();
                Pump(300);
                vm.SelectedSettingsTab = SettingsViewModel.TabLyrics;
                Pump(600);
                foreach (var lang in new[] { "en", "de" })
                {
                    Noctis.Localization.Loc.Instance.SetCulture(lang);
                    Pump(300);
                    foreach (var (name, status) in states)
                    {
                        vm.LyricsAutoFindLibrary = status is not null;
                        vm.LyricsAutoFindStatusText = status is { } st ? SettingsViewModel.FormatLyricsAutoFindStatus(st) : string.Empty;
                        Pump(500);
                        var toggle = view.GetVisualDescendants().OfType<Control>()
                            .First(c => c.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(c) == Noctis.Localization.Loc.T("Settings.LyricsAutoFindLibrary"));
                        var row = toggle.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"));
                        var card = row.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-card"));
                        var sv = view.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "SettingsScrollViewer");
                        var top = card.TranslatePoint(new Point(0, 0), sv)!.Value.Y;
                        sv.Offset = new Vector(0, Math.Max(0, sv.Offset.Y + top - 20));
                        Pump(400);
                        // The last rows of the card: the row above the switch, and its own.
                        var origin = row.TranslatePoint(new Point(0, 0), window)!.Value;
                        var full = Path.Combine(dir, "_full.png");
                        window.CaptureRenderedFrame()!.Save(full);
                        Crop(full, Path.Combine(dir, $"lyrics-status-{lang}-{name}.png"), new SKRectI(
                            (int)origin.X - 14, (int)origin.Y - 90, (int)(origin.X + row.Bounds.Width) + 14, (int)(origin.Y + row.Bounds.Height) + 14));
                        File.Delete(full);
                    }
                }
            });
        }
        finally
        {
            Noctis.Localization.Loc.Instance.SetCulture("en");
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

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
