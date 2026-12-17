using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17: pictures of Settings › Integrations design C on the real renderer: the tiles with
/// nothing connected and with some connected, every pop-up in both states, Dark and Light, the
/// smallest window, German and Russian. NOCTIS_TEST_SKIA=1 and NOCTIS_INTEGRATIONS_SHOTS_DIR set;
/// NOCTIS_INTEGRATIONS_SHOTS_ONLY narrows to the names that contain it.
/// </summary>
public class IntegrationTiles1217ShotsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "int1217s-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ITestOutputHelper _o;
    public IntegrationTiles1217ShotsTests(ITestOutputHelper o) => _o = o;

    public void Dispose()
    {
        Loc.Instance.SetCulture("en");
        UiScale.SetFactor(1.0);
        try { Directory.Delete(_root, true); } catch { }
    }

    private static AppSettings Some() => new()
    {
        DiscordRichPresenceEnabled = true,
        ScrobbleExcludedKeys = new List<string> { ScrobbleExclusionKeys.ForArtist("Kidz Bop Kids"), ScrobbleExclusionKeys.ForArtist("Rain Sounds") },
        SourceConnections =
        {
            new SourceConnection
            {
                Name = "Navidrome", Label = "Home server", Type = SourceType.Navidrome,
                BaseUriOrPath = "https://music.home.lan", Username = "nightowl", TokenOrPassword = "x",
            },
        },
    };

    [AvaloniaFact]
    public async Task Integrations_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_INTEGRATIONS_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var only = Environment.GetEnvironmentVariable("NOCTIS_INTEGRATIONS_SHOTS_ONLY");
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();

        var scenes = new List<(string Name, bool Some, bool Light, string? Popup, string Culture, double W, double H)>();
        foreach (var light in new[] { false, true })
        foreach (var some in new[] { false, true })
        {
            var tag = (light ? "light" : "dark") + "-" + (some ? "some" : "none");
            scenes.Add(($"{tag}", some, light, null, "en", 1000, 720));
            foreach (var key in SettingsViewModel.IntegrationTileOrder)
                scenes.Add(($"{tag}-{key}", some, light, key, "en", 1000, 720));
        }
        scenes.Add(("small-dark-some", true, false, null, "en", 732, 452));
        scenes.Add(("small-dark-some-discord", true, false, SettingsViewModel.IntegrationDiscord, "en", 732, 452));
        scenes.Add(("small-dark-none-servers", false, false, SettingsViewModel.IntegrationServers, "en", 732, 452));
        scenes.Add(("de-dark-some", true, false, null, "de", 1000, 720));
        scenes.Add(("ru-dark-none", false, false, null, "ru", 1000, 720));
        scenes.Add(("ru-narrow-dark-none", false, false, null, "ru", 820, 720));
        scenes.Add(("fr-dark-some-lastfm", true, false, SettingsViewModel.IntegrationLastFm, "fr", 1000, 720));
        // The pure black theme (Dark): the pop-up's rim against the dimmed page.
        scenes.Add(("black-some-servers", true, false, SettingsViewModel.IntegrationServers, "en", 1000, 720));

        foreach (var s in scenes)
        {
            if (!string.IsNullOrEmpty(only) && !s.Name.Contains(only, StringComparison.Ordinal)) continue;
            var seed = s.Some ? Some() : new AppSettings();
            seed.Language = s.Culture; // LoadAsync sets the language from the settings
            var vm = await IntegrationTiles1217Tests.NewSettings(_root, seed);
            if (s.Some)
            {
                vm.LastFmUsername = "nightowl";
                vm.IsLastFmConnected = true;
            }
            var variant = s.Light ? ThemeVariant.Light : ThemeVariant.Dark;
            AccentTestHarness.WithAccent("#E74856", variant, () =>
            {
                var view = new SettingsView { DataContext = vm };
                var window = new Window
                {
                    Width = s.W, Height = s.H, Content = view, RequestedThemeVariant = variant,
                    Background = new SolidColorBrush(Color.Parse(s.Light ? "#FFFFFF" : s.Name.StartsWith("black") ? "#000000" : "#252525")),
                };
                if (s.Name.StartsWith("black", StringComparison.Ordinal))
                    window.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/"))
                        { Source = new Uri("avares://Noctis.UI/Assets/Themes/Dark.axaml") });
                try
                {
                    window.Show();
                    ArtistOverviewShotsTests.Pump(600);
                    if (s.Popup != null)
                    {
                        vm.OpenIntegrationPopupCommand.Execute(s.Popup);
                        ArtistOverviewShotsTests.Pump(900);
                    }
                    var path = Path.Combine(dir, $"{s.Name}.png");
                    window.CaptureRenderedFrame()!.Save(path);
                    _o.WriteLine(path);
                    if (s.Popup != null)
                    {
                        var card = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "IntegrationPopupCard");
                        _o.WriteLine($"  card {card.Bounds.Width:0}x{card.Bounds.Height:0}");
                    }
                }
                finally { window.Close(); }
            });
        }
    }
}
