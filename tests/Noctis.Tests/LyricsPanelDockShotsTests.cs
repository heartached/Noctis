using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-08: pictures of the lyrics panel docked beside the Albums page (and floating, and
/// on the plain background), at 1366x768 and 1920x1080, wide and narrow, Dark and Light. Real
/// rendering only: NOCTIS_TEST_SKIA=1 and NOCTIS_PANEL_SHOTS_DIR.
/// </summary>
public class LyricsPanelDockShotsTests
{
    private sealed record Scene(string Name, int Width, int Height, bool Docked, double PanelWidth = 340,
        bool Plain = false, bool Light = false);

    private static readonly string[] Lines =
    {
        "Streetlights hum a song we used to know",
        "Every window gold and every road",
        "Leads me back to where the evenings glow",
        "And I keep driving slow",
        "Paper planes above the parking lot",
        "Little promises we never bought",
        "Hold the moment longer than we ought",
        "Say it like we forgot",
        "Turn it up, the radio is ours tonight",
        "Hands out the window catching all the light",
        "If the morning comes we'll be alright",
        "Stay a little, stay tonight",
        "Neon on the water, colours on your face",
        "Every word a little out of place",
        "Running out of time but not of space",
        "Meet me at the usual place",
        "Turn it up, the radio is ours tonight",
        "Hands out the window catching all the light",
    };

    private static void WriteMusic(string dir)
    {
        Directory.CreateDirectory(dir);
        var lrc = string.Join("\n", Lines.Select((l, i) => $"[{i * 4 / 60:00}:{i * 4 % 60:00}.00]{l}"));
        for (var t = 0; t < 8; t++)
            File.WriteAllText(Path.Combine(dir, $"song{t}.lrc"), lrc);
        // A cover: warm gradient with a sun, so the artwork background has colour to show.
        var art = new Panel
        {
            Width = 600, Height = 600,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#FF5E8A"), 0), new GradientStop(Color.Parse("#7B3FE4"), 0.55), new GradientStop(Color.Parse("#1B2A6B"), 1) },
            },
            Children =
            {
                new Border
                {
                    Width = 260, Height = 260, CornerRadius = new CornerRadius(130),
                    Background = new SolidColorBrush(Color.Parse("#FFC857")),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
        art.Measure(new Size(600, 600));
        art.Arrange(new Rect(0, 0, 600, 600));
        using var bmp = new RenderTargetBitmap(new PixelSize(600, 600));
        bmp.Render(art);
        bmp.Save(Path.Combine(dir, "cover.png"));
    }

    [AvaloniaFact]
    public void Panel_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_PANEL_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var music = Path.Combine(dir, "music");
        WriteMusic(music);
        ArtistOverviewShotsTests.EnsureAppStyles();
        UiScale.Install();
        var scenes = new[]
        {
            new Scene("1366 docked dark", 1366, 768, true),
            new Scene("1366 floating dark (setting off)", 1366, 768, false),
            new Scene("1366 docked light", 1366, 768, true, Light: true),
            new Scene("1366 docked plain dark", 1366, 768, true, Plain: true),
            new Scene("1366 docked plain light", 1366, 768, true, Plain: true, Light: true),
            new Scene("1920 docked wide 560", 1920, 1080, true, 560),
            new Scene("1920 docked narrow 280", 1920, 1080, true, 280),
            new Scene("1920 floating wide 560 (setting off)", 1920, 1080, false, 560),
            new Scene("780 docked window too narrow (floats)", 780, 600, true),
        };
        var only = Environment.GetEnvironmentVariable("NOCTIS_PANEL_SHOTS_ONLY");
        foreach (var scene in scenes)
        {
            if (!string.IsNullOrEmpty(only) && !scene.Name.Contains(only, StringComparison.Ordinal)) continue;
            var store = new LyricsPanelDockTests.MemorySettingsPersistence
            {
                Json = JsonSerializer.Serialize(new AppSettings
                {
                    LyricsPanelDocked = scene.Docked,
                    LyricsPanelOpen = scene.Docked,
                    LyricsPanelWidth = scene.PanelWidth,
                    LyricsPanelPlainBackground = scene.Plain,
                }),
            };
            using var b = LyricsPanelDockTests.Start(store, scene.Width, scene.Height,
                scene.Light ? ThemeVariant.Light : ThemeVariant.Dark, music);
            b.Window.FontFamily = new FontFamily("fonts:Inter#Inter");
            // The boot restores the saved window size (1280 wide): the scene's size after it.
            b.Window.Width = scene.Width;
            b.Window.Height = scene.Height;
            ArtistAboutSheetTests.PumpFor(100);
            var nav = typeof(Noctis.ViewModels.MainWindowViewModel).GetMethod("Navigate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            nav.Invoke(b.Vm, ["albums"]);
            b.Vm.Player.ReplaceQueueAndPlay(b.Provider.GetRequiredService<ILibraryService>().Tracks.ToList(), 0);
            if (!scene.Docked) b.Vm.ToggleLyricsPanelCommand.Execute(null);
            ArtistAboutSheetTests.PumpUntil(() => b.Vm.Lyrics.LyricLines.Count > 0, 4000);
            // Paused at 0:33 (line 8): the fake player's clock does not move, the sync timer would
            // pull the lines back to the song's start.
            b.Vm.Player.PlayPauseCommand.Execute(null);
            ArtistAboutSheetTests.PumpFor(200);
            b.Vm.Player.Position = TimeSpan.FromSeconds(33);
            ArtistAboutSheetTests.PumpFor(2000);
            b.Window.CaptureRenderedFrame()!.Save(Path.Combine(dir, scene.Name + ".png"));
            File.AppendAllText(Path.Combine(dir, "log.txt"),
                $"{scene.Name}: shown {b.Vm.IsLyricsPanelShown} beside {b.Vm.IsLyricsPanelBesidePage} inset {b.Vm.LyricsPanelPageInset} " +
                $"width {b.Vm.LyricsPanelWidth} host {b.Vm.LyricsPanelHostWidth} lines {b.Vm.Lyrics.LyricLines.Count} active {b.Vm.Lyrics.ActiveLineIndex} " +
                $"scroll {b.Vm.Lyrics.ScrollLineIndex} state {b.Vm.Player.State} sync {b.Vm.Lyrics.IsSyncTabSelected}"
                + Environment.NewLine);
        }
    }
}
