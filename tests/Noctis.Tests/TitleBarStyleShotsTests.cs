using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Settings ▸ Appearance ▸ Title Bar (Discord 12-15): pictures of the main window with each title
/// bar style on the main pages, in Dark, Light and Ink, at 100 % and 200 % Interface Size. Real
/// rendering only: NOCTIS_TEST_SKIA=1 and NOCTIS_TITLEBAR_SHOTS_DIR (NOCTIS_TITLEBAR_SHOTS_ONLY
/// narrows to names containing it). Headless has no system title bar: Default shows the window's
/// client area only, as the system bar would sit above it.
/// </summary>
public class TitleBarStyleShotsTests
{
    [AvaloniaFact]
    public void TitleBar_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_TITLEBAR_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var only = Environment.GetEnvironmentVariable("NOCTIS_TITLEBAR_SHOTS_ONLY");
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        UiScale.Install();
        var scenes = new List<(string Name, string Style, string Theme, string Page, double Scale, int W, int H, string Extra)>();
        foreach (var style in new[] { "Default", "Windows", "Mac" })
        foreach (var theme in new[] { Noctis.App.ThemeDark, Noctis.App.ThemeLight, Noctis.App.ThemeInk })
        foreach (var scale in new[] { 1.0, 2.0 })
        foreach (var page in new[] { "home", "albums", "album", "lyrics", "settings" })
        {
            var (w, h) = scale == 2.0 ? (1920, 1080) : (1280, 800);
            scenes.Add(($"{style.ToLowerInvariant()}-{theme.ToLowerInvariant()}-{(int)(scale * 100)}-{page}", style, theme, page, scale, w, h, ""));
        }
        foreach (var style in new[] { "Windows", "Mac" })
        {
            scenes.Add(($"{style.ToLowerInvariant()}-dark-100-albums-minwindow", style, Noctis.App.ThemeDark, "albums", 1.0, 780, 500, ""));
            scenes.Add(($"{style.ToLowerInvariant()}-dark-60-songs", style, Noctis.App.ThemeDark, "songs", 0.6, 1280, 800, ""));
            scenes.Add(($"{style.ToLowerInvariant()}-dark-100-albums-nosidebar", style, Noctis.App.ThemeDark, "albums", 1.0, 1280, 800, "nosidebar"));
            scenes.Add(($"{style.ToLowerInvariant()}-dark-100-albums-glass", style, Noctis.App.ThemeDark, "albums", 1.0, 1280, 800, "glass"));
            scenes.Add(($"{style.ToLowerInvariant()}-dark-100-albums-inactive", style, Noctis.App.ThemeDark, "albums", 1.0, 1280, 800, "inactive"));
            scenes.Add(($"{style.ToLowerInvariant()}-dark-100-albums-queue", style, Noctis.App.ThemeDark, "albums", 1.0, 1280, 800, "queue"));
            scenes.Add(($"{style.ToLowerInvariant()}-dark-100-lyrics-queue", style, Noctis.App.ThemeDark, "lyrics", 1.0, 1280, 800, "queue"));
            scenes.Add(($"{style.ToLowerInvariant()}-dark-100-settings-small", style, Noctis.App.ThemeDark, "settings", 1.0, 900, 600, ""));
        }
        foreach (var theme in new[] { Noctis.App.ThemeDark, Noctis.App.ThemeLight })
            scenes.Add(($"row-{theme.ToLowerInvariant()}-settings-appearance", "Windows", theme, "settings", 1.0, 1280, 800, "appearance"));

        var host = Avalonia.Application.Current!;
        foreach (var scene in scenes)
        {
            if (!string.IsNullOrEmpty(only) && !scene.Name.Contains(only, StringComparison.Ordinal)) continue;
            var oldVariant = host.RequestedThemeVariant;
            var app = new Noctis.App { ThemeHost = host };
            app.SetTheme(scene.Theme);
            UiScale.SetFactor(scene.Scale);
            if (scene.Extra == "glass") AppGlass.Set(true, Color.Parse("#1C1C1E"), Color.Parse("#1C1C1E"));
            using var b = ArtistAboutSheetTests.Start(scene.W, scene.H,
                scene.Theme == Noctis.App.ThemeLight ? ThemeVariant.Light : ThemeVariant.Dark);
            try
            {
                b.Window.DataTemplates.Insert(0, new CachedViewLocator(new Dictionary<Type, Func<Control>>
                {
                    [typeof(LibrarySongsViewModel)] = () => new LibrarySongsView(),
                    [typeof(AlbumDetailViewModel)] = () => new AlbumDetailView(),
                    [typeof(LyricsViewModel)] = () => new LyricsView(),
                }));
                b.Window.FontFamily = new FontFamily("fonts:Inter#Inter");
                b.Window.Width = scene.W;
                b.Window.Height = scene.H;
                b.Vm.Settings.TitleBarStyle = scene.Style;
                if (scene.Extra == "nosidebar") b.Vm.Settings.SidebarAutoHide = true;
                ArtistAboutSheetTests.PumpFor(100);
                FullScreenWindowButtonsShotsTests.Open(b, scene.Page);
                if (scene.Extra == "queue") b.Vm.Player.IsQueuePopupOpen = true;
                ArtistAboutSheetTests.PumpFor(scene.Page == "settings" ? 1500 : 600);
                if (scene.Extra == "appearance")
                {
                    b.Vm.Settings.SelectedSettingsTab = SettingsViewModel.TabAppearance;
                    ArtistAboutSheetTests.PumpFor(800);
                    b.Window.GetVisualDescendants().OfType<ComboBox>().First(c => c.Name == "TitleBarStyleCombo").BringIntoView();
                    ArtistAboutSheetTests.PumpFor(800);
                }
                if (scene.Extra == "inactive")
                {
                    var caption = b.Window.FindControl<WindowCaptionButtons>("WindowCaption")!;
                    // The headless window counts as active: the class is set by hand right before the frame.
                    caption.Classes.Set("inactive", true);
                    ArtistAboutSheetTests.Pump(1);
                }
                b.Window.CaptureRenderedFrame()!.Save(Path.Combine(dir, scene.Name + ".png"));
            }
            finally
            {
                if (scene.Extra == "glass") AppGlass.Clear();
                UiScale.SetFactor(1.0);
                foreach (var layer in host.Resources.MergedDictionaries.OfType<ResourceLayer>().ToList())
                    host.Resources.MergedDictionaries.Remove(layer);
                host.RequestedThemeVariant = oldVariant;
            }
        }
    }
}
