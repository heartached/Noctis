using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Controls;
using Noctis.Views;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #289: pictures of the window in full screen on every kind of page, to see the window
/// buttons against each page's own top-right buttons. Real rendering only:
/// NOCTIS_TEST_SKIA=1 and NOCTIS_FULLSCREEN_SHOTS_DIR.
/// </summary>
public class FullScreenWindowButtonsShotsTests
{
    private sealed record Scene(string Name, string Page, ThemeVariant Theme, double Scale = 1.0,
        bool Glass = false, bool FullScreen = true, int Width = 1400, int Height = 900);

    [AvaloniaFact]
    public void FullScreen_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_FULLSCREEN_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var only = Environment.GetEnvironmentVariable("NOCTIS_FULLSCREEN_SHOTS_ONLY");
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        UiScale.Install();
        var scenes = new List<Scene>();
        foreach (var page in new[] { "home", "songs", "albums", "artists", "album", "artist", "settings", "lyrics" })
            scenes.Add(new Scene("fs-" + page, page, ThemeVariant.Dark));
        scenes.Add(new Scene("fs-albums-light", "albums", ThemeVariant.Light));
        scenes.Add(new Scene("fs-albums-glass", "albums", ThemeVariant.Dark, Glass: true));
        scenes.Add(new Scene("fs-albums-ui200", "albums", ThemeVariant.Dark, Scale: 2.0, Width: 1920, Height: 1080));
        scenes.Add(new Scene("fs-album-ui200", "album", ThemeVariant.Dark, Scale: 2.0, Width: 1920, Height: 1080));
        scenes.Add(new Scene("fs-albums-minwindow", "albums", ThemeVariant.Dark, Width: 780, Height: 500));
        scenes.Add(new Scene("normal-albums", "albums", ThemeVariant.Dark, FullScreen: false));
        foreach (var scene in scenes)
        {
            if (!string.IsNullOrEmpty(only) && !scene.Name.Contains(only, StringComparison.Ordinal)) continue;
            UiScale.SetFactor(scene.Scale);
            if (scene.Glass) AppGlass.Set(true, Color.Parse("#1C1C1E"), Color.Parse("#1C1C1E"));
            using var b = ArtistAboutSheetTests.Start(scene.Width, scene.Height, scene.Theme);
            try
            {
                b.Window.DataTemplates.Insert(0, new CachedViewLocator(new Dictionary<Type, Func<Control>>
                {
                    [typeof(LibrarySongsViewModel)] = () => new LibrarySongsView(),
                    [typeof(AlbumDetailViewModel)] = () => new AlbumDetailView(),
                    [typeof(LyricsViewModel)] = () => new LyricsView(),
                }));
                b.Window.FontFamily = new FontFamily("fonts:Inter#Inter");
                b.Window.Width = scene.Width;
                b.Window.Height = scene.Height;
                ArtistAboutSheetTests.PumpFor(100);
                Open(b, scene.Page);
                if (scene.FullScreen) b.Window.WindowState = WindowState.FullScreen;
                ArtistAboutSheetTests.PumpFor(scene.Page == "settings" ? 1500 : 500);
                b.Window.CaptureRenderedFrame()!.Save(Path.Combine(dir, scene.Name + ".png"));
                var bar = b.Window.FindControl<Border>("FullScreenCaption")!;
                File.AppendAllText(Path.Combine(dir, "log.txt"),
                    $"{scene.Name}: state {b.Window.WindowState} bar visible {bar.IsVisible} opacity {bar.Opacity} classes {string.Join(' ', bar.Classes)} bounds {bar.Bounds}" + Environment.NewLine);
            }
            finally
            {
                if (scene.Glass) AppGlass.Clear();
                UiScale.SetFactor(1.0);
            }
        }
    }

    internal static void Open(ArtistAboutSheetTests.Boot b, string page)
    {
        var navigate = typeof(MainWindowViewModel).GetMethod("Navigate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        switch (page)
        {
            case "album":
                b.Vm.OpenAlbumDetail(b.Provider.GetRequiredService<ILibraryService>().Albums.First());
                break;
            case "artist":
                ArtistAboutSheetTests.OpenArtist(b);
                break;
            case "settings":
                b.Vm.OpenSettingsCommand.Execute(null);
                break;
            case "lyrics":
                b.Vm.ShowLyricsPage();
                break;
            default:
                navigate.Invoke(b.Vm, [page]);
                break;
        }
        ArtistAboutSheetTests.Pump();
    }
}
