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

namespace Noctis.Tests;

/// <summary>
/// GitHub #291: pictures of Settings › Integrations › Scrobbling with the shared card under the
/// two services: nothing set to not scrobble, and a few of each kind with the list open (one song
/// and one album no longer in the library), on Dark and Light, and at Interface Size 200 %.
/// Real rendering only: NOCTIS_TEST_SKIA=1 and NOCTIS_SCROBBLE_SHOTS_DIR set.
/// </summary>
public class ScrobbleSettingsShotsTests
{
    private readonly ITestOutputHelper _o;
    public ScrobbleSettingsShotsTests(ITestOutputHelper o) => _o = o;

    private sealed class NoPlays : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    [AvaloniaFact]
    public async Task ScrobblingCard_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_SCROBBLE_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();

        var library = new FakeLibraryService();
        var songs = new[] { ("Ribs", "Lorde"), ("Motion Sickness", "Phoebe Bridgers"), ("A Very Long Song Title That Has To Trim Somewhere Near The Edge", "Mitski") }
            .Select(s => new Track { Id = Guid.NewGuid(), Title = s.Item1, Artist = s.Item2, Duration = TimeSpan.FromMinutes(4) }).ToList();
        library.TrackList.AddRange(songs);
        var album = new Album { Id = Guid.NewGuid(), Name = "Pure Heroine", Artist = "Lorde" };
        ((List<Album>)library.Albums).Add(album);
        library.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = "Daft Punk" });
        var keys = songs.Select(s => ScrobbleExclusionKeys.ForTrack(s.Id))
            .Append(ScrobbleExclusionKeys.ForTrack(Guid.NewGuid()))
            .Append(ScrobbleExclusionKeys.ForAlbum(album.Id))
            .Append(ScrobbleExclusionKeys.ForAlbum(Guid.NewGuid()))
            .Append(ScrobbleExclusionKeys.ForArtist("Daft Punk"))
            .ToList();

        foreach (var (name, light, scale, withList) in new[]
                 {
                     ("Scrobbling card empty", false, 1.0, false),
                     ("Scrobbling card list", false, 1.0, true),
                     ("Scrobbling card empty Light", true, 1.0, false),
                     ("Scrobbling card list Light", true, 1.0, true),
                     ("Scrobbling card list UI 200", false, 2.0, true),
                 })
        {
            var root = Path.Combine(Path.GetTempPath(), "NoctisTests", "scrob-shots-" + Guid.NewGuid().ToString("N"));
            var persistence = new PersistenceService(root);
            await persistence.SaveSettingsAsync(new AppSettings { ScrobbleExcludedKeys = withList ? keys : null, ScrobbleThresholdPercent = 75 });
            var vm = new SettingsViewModel(persistence, library, new NoPlays());
            await vm.LoadAsync();
            vm.SelectedSettingsTab = SettingsViewModel.TabIntegrations;
            UiScale.SetFactor(scale);
            var variant = light ? ThemeVariant.Light : ThemeVariant.Dark;
            AccentTestHarness.WithAccent("#E74856", variant, () =>
            {
                var view = new SettingsView { DataContext = vm };
                var window = new Window
                {
                    Width = 1100 * scale, Height = 1500 * scale, Content = view,
                    RequestedThemeVariant = variant,
                    Background = new SolidColorBrush(Color.Parse(light ? "#F2F2F2" : "#141414")),
                };
                try
                {
                    window.Show();
                    ArtistOverviewShotsTests.Pump(500);
                    // Integrations design C (owner 12-17): the rows are in the Scrobble settings pop-up.
                    vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationScrobble);
                    if (withList) vm.ToggleNotScrobbledListCommand.Execute(null);
                    ArtistOverviewShotsTests.Pump(1200);
                    var card = view.GetVisualDescendants().OfType<Control>().Single(b => b.Name == "IntegrationPopupCard");
                    var sv = view.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "SettingsScrollViewer");
                    // The services card above it in the picture too: the card is read under them.
                    var top = card.TranslatePoint(new Point(0, 0), sv)!.Value.Y;
                    sv.Offset = new Vector(0, Math.Max(0, sv.Offset.Y + top - 260 * scale));
                    ArtistOverviewShotsTests.Pump(600);
                    var origin = card.TranslatePoint(new Point(0, 0), window)!.Value;
                    var full = Path.Combine(dir, $"_{name}-full.png");
                    window.CaptureRenderedFrame()!.Save(full);
                    var path = Path.Combine(dir, $"{name}.png");
                    Crop(full, path, new SKRectI(
                        (int)(origin.X - 14 * scale), (int)(origin.Y - 260 * scale),
                        // Bounds are in the view's own units; the window's are scaled by Interface Size.
                        (int)(origin.X + (card.Bounds.Width + 14) * scale), (int)(origin.Y + (card.Bounds.Height + 14) * scale)));
                    File.Delete(full);
                    _o.WriteLine(path);
                }
                finally
                {
                    window.Close();
                    UiScale.SetFactor(1.0);
                }
            });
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
