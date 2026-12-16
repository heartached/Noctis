using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;
using Path = System.IO.Path;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-16: pictures of Settings › Folders and scanning (the Skip songs you already have
/// switch) and Settings › Advanced › Disk Usage (sizes counting, then known), dark and light, at
/// 100 % and 200 % interface size. Only with real rendering (NOCTIS_TEST_SKIA=1) and
/// NOCTIS_1216_SETTINGS_SHOTS_DIR set.
/// </summary>
[Collection("Localization")]
public class SettingsCards1216ShotsTests
{
    [AvaloniaFact]
    public async Task Cards_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_1216_SETTINGS_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        UiScale.Install();
        Noctis.Localization.Loc.Instance.SetCulture("en");

        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", "shots1216-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "artwork"));
        File.WriteAllText(Path.Combine(root, "library.json"), new string('x', 380_000));
        File.WriteAllText(Path.Combine(root, "artwork", "a.jpg"), new string('y', 900_000));
        var music = Directory.CreateDirectory(Path.Combine(root, "FLAC", "Sia")).FullName;

        foreach (var (scale, light) in new[] { (1.0, false), (2.0, false), (1.0, true), (2.0, true) })
        {
            UiScale.SetFactor(scale);
            var name = $"{(light ? "light" : "dark")}-ui{(int)(scale * 100)}";
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoPlays());
            await vm.LoadAsync();
            await vm.AddFolderPath(music, autoScan: false);
            vm.SkipKnownSongs = true;
            var theme = light ? ThemeVariant.Light : ThemeVariant.Dark;
            var view = new SettingsView { DataContext = vm };
            var window = new Window
            {
                Width = 1100 * scale, Height = 1300 * scale, Content = view,
                RequestedThemeVariant = theme,
                Background = new SolidColorBrush(Color.Parse(light ? "#F2F2F2" : "#141414")),
            };
            try
            {
                AccentTestHarness.WithAccent("#E74856", theme, () =>
                {
                    window.Show();
                    ArtistOverviewShotsTests.Pump(300);

                    vm.SelectedSettingsTab = SettingsViewModel.TabLibrary;
                    ArtistOverviewShotsTests.Pump(600);
                    var toggle = view.GetVisualDescendants().OfType<Control>()
                        .First(c => c.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(c) == Noctis.Localization.Loc.T("Settings.SkipKnownSongs"));
                    Shoot(window, view, toggle.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-card")),
                        Path.Combine(dir, $"folders-{name}.png"));

                    vm.SelectedSettingsTab = SettingsViewModel.TabAdvanced;
                    ArtistOverviewShotsTests.Pump(800);
                    var card = StorageSizesLoadingTests.StorageSpinners(view)[0]
                        .GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-card"));
                    Shoot(window, view, card, Path.Combine(dir, $"sizes-known-{name}.png"));

                    // A first count: no number yet, the circles turning. Two rows already in.
                    vm.StorageArtwork = vm.StorageTotal = vm.StorageSettings = vm.StoragePlaylists = null;
                    vm.IsStorageCounting = true;
                    ArtistOverviewShotsTests.Pump(400);
                    Shoot(window, view, card, Path.Combine(dir, $"sizes-counting-{name}.png"));
                    vm.IsStorageCounting = false;
                });
            }
            finally
            {
                window.Close();
                UiScale.SetFactor(1.0);
            }
        }
        try { Directory.Delete(root, true); } catch { }
    }

    private static void Shoot(Window window, SettingsView view, Control card, string path)
    {
        var sv = view.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "SettingsScrollViewer");
        var top = card.TranslatePoint(new Point(0, 0), sv)!.Value.Y;
        sv.Offset = new Vector(0, Math.Max(0, sv.Offset.Y + top - 20));
        ArtistOverviewShotsTests.Pump(400);
        // Both corners through the visual tree: the interface size scales the page by a transform.
        var origin = card.TranslatePoint(new Point(0, 0), window)!.Value;
        var corner = card.TranslatePoint(new Point(card.Bounds.Width, card.Bounds.Height), window)!.Value;
        var scaling = window.RenderScaling;
        var full = path + ".full.png";
        window.CaptureRenderedFrame()!.Save(full);
        using (var bmp = SKBitmap.Decode(full))
        {
            var rect = SKRectI.Intersect(new SKRectI(
                (int)((origin.X - 12) * scaling), (int)((origin.Y - 12) * scaling),
                (int)((corner.X + 12) * scaling), (int)((corner.Y + 12) * scaling)),
                new SKRectI(0, 0, bmp.Width, bmp.Height));
            using var sub = new SKBitmap(rect.Width, rect.Height);
            bmp.ExtractSubset(sub, rect);
            using var img = SKImage.FromBitmap(sub);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            using var fs = File.Create(path);
            data.SaveTo(fs);
        }
        File.Delete(full);
    }

    private sealed class NoPlays : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
