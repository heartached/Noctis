using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Light theme, an album with no cover: the album page showed white text on a white page. The
/// page text colour (PageForegroundBrush, white until a tint is applied) is set by ApplyTint, which
/// only ran from OnHeaderArtPathChanged; with no cover the path stays null, the setter changes
/// nothing and the white default stayed. Checked on the mounted view with the real theme
/// resources (Light and a light custom theme, Gray as the control), with and without a cover;
/// NOCTIS_TEST_SKIA=1 also reads the title's real pixels.
/// </summary>
public class AlbumNoCoverLightThemeTests
{
    private static readonly CustomThemeDefinition PaperLight = new()
    {
        Id = "paperlight", Name = "Paper Light", BaseMode = "Light",
        MainBackgroundHex = "#F4EFE6", SidebarBackgroundHex = "#EAE3D6", AccentHex = "#136F8C",
    };

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
    }

    private static Color Solid(IBrush? brush) => brush is ISolidColorBrush s
        ? Color.FromArgb((byte)Math.Round(s.Color.A * s.Opacity), s.Color.R, s.Color.G, s.Color.B)
        : throw new InvalidOperationException($"not a solid brush: {brush}");

    private static void WriteCover(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bmp = new SKBitmap(64, 64);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(new SKColor(0x30, 0x60, 0x90));
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    private sealed record Seen(string Case, Color Page, Color Title, Color Row, double TitleInk);

    private static Seen Mount(string theme, bool cover)
    {
        var lib = new FakeLibraryService();
        using var persistence = new TestPersistenceService();
        var album = new Album { Id = Guid.NewGuid(), Name = "Nameless", Artist = "Band", Tracks = new List<Track>() };
        album.Tracks.Add(new Track
        {
            Id = Guid.NewGuid(), FilePath = TestPaths.Primary("nocover", "Nameless", "01 Opening.flac"),
            Title = "Opening", Artist = "Band", AlbumArtist = "Band", Album = "Nameless", TrackNumber = 1,
        });
        if (cover) WriteCover(persistence.GetArtworkPath(album.Id));
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var vm = new AlbumDetailViewModel(album, player, persistence, lib, new SidebarViewModel(persistence, lib),
            new RebuildKeepsScroll223Tests.NoLastFm());
        Assert.Equal(cover, vm.HeaderArtPath != null);
        var view = new AlbumDetailView { DataContext = vm };
        var window = new Window { Width = 1280, Height = 900, Content = view };
        window.Show();
        try
        {
            Pump(300);
            var page = Solid(view.Background);
            if (vm.BackgroundBrush != null) page = Solid(vm.BackgroundBrush);
            var title = view.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Nameless" && t.FontSize >= 30);
            var row = view.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Opening");
            var titleColor = ViewThemeVisibilityTests.Over(Solid(title.Foreground), page);
            var rowColor = ViewThemeVisibilityTests.Over(Solid(row.Foreground), page);

            // Real pixels: the title's strongest ink against the page behind it.
            double ink = double.NaN;
            if (HeadlessTestApp.RealRendering && window.CaptureRenderedFrame() is { } frame)
            {
                var at = title.TranslatePoint(default, window)!.Value;
                var size = frame.PixelSize;
                var raw = new byte[size.Width * size.Height * 4];
                var handle = System.Runtime.InteropServices.GCHandle.Alloc(raw, System.Runtime.InteropServices.GCHandleType.Pinned);
                try { frame.CopyPixels(new PixelRect(size), handle.AddrOfPinnedObject(), raw.Length, size.Width * 4); }
                finally { handle.Free(); }
                ink = 1;
                for (var y = (int)at.Y; y < Math.Min(size.Height, at.Y + title.Bounds.Height); y++)
                    for (var x = (int)at.X; x < Math.Min(size.Width, at.X + title.Bounds.Width); x++)
                    {
                        var i = (y * size.Width + x) * 4;
                        ink = Math.Max(ink, ViewThemeVisibilityTests.Contrast(Color.FromRgb(raw[i + 2], raw[i + 1], raw[i]), page));
                    }
            }
            return new Seen($"{theme} {(cover ? "cover" : "no cover")}", page, titleColor, rowColor, ink);
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
    }

    [AvaloniaFact]
    public void AlbumPage_TextReadsOnThePage_OnLightThemes_WithAndWithoutACover()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var host = Application.Current!;
        var oldVariant = host.RequestedThemeVariant;
        var app = new Noctis.App { ThemeHost = host, CustomThemeResolver = id => id == PaperLight.Id ? PaperLight : null };
        var failures = new List<string>();
        try
        {
            app.SetAccent("#E74856");
            foreach (var theme in new[] { Noctis.App.ThemeLight, "Custom:" + PaperLight.Id, Noctis.App.ThemeGray })
            {
                app.SetTheme(theme);
                foreach (var cover in new[] { false, true })
                {
                    var s = Mount(theme, cover);
                    var title = ViewThemeVisibilityTests.Contrast(s.Title, s.Page);
                    var row = ViewThemeVisibilityTests.Contrast(s.Row, s.Page);
                    if (title < 4.5) failures.Add($"{s.Case}: title {s.Title} on {s.Page} = {title:F2}");
                    if (row < 4.5) failures.Add($"{s.Case}: track row {s.Row} on {s.Page} = {row:F2}");
                    if (!double.IsNaN(s.TitleInk) && s.TitleInk < 4.5)
                        failures.Add($"{s.Case}: title pixels on {s.Page} reach only {s.TitleInk:F2}");
                }
            }
        }
        finally
        {
            foreach (var layer in host.Resources.MergedDictionaries.OfType<Noctis.Helpers.ResourceLayer>().ToList())
                host.Resources.MergedDictionaries.Remove(layer);
            host.RequestedThemeVariant = oldVariant;
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
