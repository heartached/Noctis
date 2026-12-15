using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;
using static Noctis.Tests.MiniPlayerFullArtworkTests;

namespace Noctis.Tests;

/// <summary>
/// Full Artwork's cover decode (Discord 12-04, Mantis: "a full 3000x3000 would be sick"): the
/// cover is PixelExact, so it is decoded at the device pixels it is drawn at, never above the
/// source's own width; a bigger window decodes a bigger copy, and leaving the mode (the form
/// root is unbound) drops that copy from memory instead of keeping it cached.
/// </summary>
[Collection("ArtworkCache")]
public class MiniPlayerFullArtworkCoverTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("noctis-fullart").FullName;
    private readonly ITestOutputHelper _out;

    public MiniPlayerFullArtworkCoverTests(ITestOutputHelper output)
    {
        _out = output;
        ArtworkCache.DisposeGrace = TimeSpan.Zero;
        ArtworkCache.ClearForTests();
        CachedImage.ExactResizeDelay = TimeSpan.FromMilliseconds(20);
    }

    public void Dispose()
    {
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = null;
        ArtworkCache.DisposeGrace = TimeSpan.FromSeconds(2);
        CachedImage.ExactResizeDelay = TimeSpan.FromMilliseconds(200);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static Bitmap? Shown(MiniPlayerWindow win) =>
        win.FindControl<CachedImage>("LargeArtImage")!.Source as Bitmap;

    [AvaloniaFact]
    public async Task TheCover_IsDecodedAtTheSizeItIsDrawn_AndDroppedWhenTheModeEnds()
    {
        ArtworkCache.DecoderOverride = (_, width) =>
            new WriteableBitmap(new PixelSize(width, width), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        var path = Path.Combine(_dir, "cover.jpg");
        File.WriteAllBytes(path, new byte[16]);

        var vm = MakeViewModel();
        vm.Player.CurrentArtPath = path;
        var win = new MiniPlayerWindow { DataContext = vm, Width = 340, Height = 432 };
        win.Show();
        await PumpFor(250);
        try
        {
            vm.ToggleFullArtworkCommand.Execute(null);
            await PumpUntil(() => vm.Form == MiniPlayerForm.LargeIcon && SizeIs(win, 400, 400));
            await PumpFor(350);
            win.Width = 1200;
            win.Height = 1000;
            // Uniform in the card's 1197x997 slot (the 1.5 px border inside the 1200x1000
            // window): the square cover is drawn, and decoded, at the slot's height.
            var slot = win.FindControl<Panel>("LargeArtClip")!;
            await PumpUntil(() => Shown(win)?.PixelSize.Width > 900);
            await PumpFor(200);
            var drawn = (int)Math.Ceiling(Math.Min(slot.Bounds.Width, slot.Bounds.Height) - 0.001);
            Assert.InRange(drawn, 990, 1000);
            Assert.Equal(drawn, Shown(win)!.PixelSize.Width);

            vm.ToggleFullArtworkCommand.Execute(null);
            await PumpUntil(() => vm.Form == MiniPlayerForm.Card && SizeIs(win, 340, 432));
            await PumpFor(300);
            Assert.Equal(MiniPlayerForm.Card, vm.Form);
            Assert.Null(ArtworkCache.TryGet(path, drawn, exact: true));
        }
        finally { win.Close(); }
    }

    /// <summary>Measurement for the report (real decode of a 3000x3000 PNG, headless at 100%):
    /// the largest cover the tall card could show before (549x840, the last size before the
    /// lyrics split) against Full Artwork at 1400x1400 and a wide 2400x1400 window.</summary>
    private string WriteCover(string name, int width, int height)
    {
        var path = Path.Combine(_dir, name);
        using var bmp = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.DarkSlateBlue);
            using var paint = new SKPaint { Color = SKColors.Orange, IsAntialias = true };
            canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) * 0.4f, paint);
            using var edge = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(4, width / 100f) };
            canvas.DrawRect(new SKRect(0, 0, width, height), edge);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    /// <summary>Pictures for the report (NOCTIS_TEST_SKIA=1, NOCTIS_FULLART_SHOTS=dir): a square
    /// cover in a square and in a wide window, the controls hidden and hovered, and the tall card
    /// reached by size (unchanged).</summary>
    [AvaloniaFact]
    public async Task Shots()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_FULLART_SHOTS");
        if (Environment.GetEnvironmentVariable("NOCTIS_TEST_SKIA") != "1" || string.IsNullOrEmpty(dir))
            Assert.Skip("needs real Skia rendering (NOCTIS_TEST_SKIA=1) and NOCTIS_FULLART_SHOTS");
        Directory.CreateDirectory(dir);
        var path = WriteCover("square.png", 1200, 1200);

        var vm = MakeViewModel();
        vm.Player.CurrentTrack = new Track { Title = "Kumari Kandamned", Artist = "Artist", FilePath = @"C:	.flac", Duration = TimeSpan.FromMinutes(4) };
        vm.Player.CurrentArtPath = path;
        vm.Player.AlbumArt = ArtworkCache.LoadAndCache(path, 512); // what a track change loads with it
        var win = new MiniPlayerWindow { DataContext = vm, Width = 340, Height = 520 };
        win.Show();
        try
        {
            async Task Shot(string name)
            {
                await PumpFor(600);
                win.CaptureRenderedFrame()!.Save(Path.Combine(dir, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
            await Shot("tall-card-by-size");

            vm.ToggleFullArtworkCommand.Execute(null);
            await Landed(() => vm.IsFullArtworkActive && SizeIs(win, 400, 400));
            win.MouseMove(new Point(-50, -50));
            await Shot("fullart-400-rest");
            win.FindControl<Panel>("RootPanel")!.Clip = null; // headless hit test (see MiniPlayerFullArtworkTests)
            win.MouseMove(new Point(200, 200));
            await Shot("fullart-400-hover");

            win.MouseMove(new Point(-50, -50));
            win.Width = 760;
            win.Height = 420;
            await Shot("fullart-760x420-rest");
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Measure_A3000PxCover()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_TEST_SKIA") != "1")
            Assert.Skip("needs real Skia bitmaps (NOCTIS_TEST_SKIA=1): headless bitmaps are 1x1");
        var path = Path.Combine(_dir, "cover3000.png");
        using (var bmp = new SKBitmap(3000, 3000))
        {
            using (var canvas = new SKCanvas(bmp))
            {
                canvas.Clear(SKColors.DarkSlateBlue);
                using var paint = new SKPaint { Color = SKColors.Orange };
                canvas.DrawCircle(1500, 1500, 1200, paint);
            }
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, data.ToArray());
        }

        var vm = MakeViewModel();
        vm.Player.CurrentArtPath = path;
        var win = new MiniPlayerWindow { DataContext = vm, Width = 549, Height = 840 };
        win.Show();
        try
        {
            string Line(string what)
            {
                var b = Shown(win);
                var bytes = b == null ? 0 : (long)b.PixelSize.Width * b.PixelSize.Height * 4;
                return $"{what}: form={vm.Form} window={win.ClientSize.Width}x{win.ClientSize.Height} " +
                       $"cover decode={b?.PixelSize.Width}x{b?.PixelSize.Height} ({bytes / 1048576.0:0.0} MB) " +
                       $"cache resident={ArtworkCache.ResidentBytes / 1048576.0:0.0} MB in {ArtworkCache.Count} entries";
            }

            // UniformToFill in the 546x837 slot: decoded at the slot's height.
            await PumpUntil(() => Shown(win)?.PixelSize.Width > 800, 20000);
            Assert.Equal(MiniPlayerForm.LargeIcon, vm.Form);
            Assert.InRange(Shown(win)!.PixelSize.Width, 830, 840);
            _out.WriteLine(Line("before (tall card, largest)"));

            vm.ToggleFullArtworkCommand.Execute(null);
            await PumpUntil(() => vm.IsFullArtworkActive && SizeIs(win, 400, 400));
            await PumpFor(350);
            win.Width = 1400;
            win.Height = 1400;
            await PumpUntil(() => Shown(win)?.PixelSize.Width > 1300, 20000);
            await PumpFor(200);
            Assert.InRange(Shown(win)!.PixelSize.Width, 1390, 1400);
            _out.WriteLine(Line("Full Artwork 1400x1400"));

            var at1400 = Shown(win)!.PixelSize.Width;
            win.Width = 2400;
            await PumpFor(400);
            Assert.Equal(at1400, Shown(win)!.PixelSize.Width);
            _out.WriteLine(Line("Full Artwork 2400x1400"));

            win.Width = 3200;
            win.Height = 3200;
            await PumpUntil(() => Shown(win)?.PixelSize.Width == 3000, 20000);
            // Never above the source's own width.
            Assert.Equal(3000, Shown(win)!.PixelSize.Width);
            _out.WriteLine(Line("Full Artwork 3200x3200"));

            // Back to the tall card it came from (549 wide: the tall card's own band, not the
            // raw lyrics threshold), which decodes its own size again.
            vm.ToggleFullArtworkCommand.Execute(null);
            await Landed(() => vm.Form == MiniPlayerForm.LargeIcon && !vm.IsFullArtworkMode && SizeIs(win, 549, 840));
            await PumpUntil(() => Shown(win)?.PixelSize.Width < 1000, 20000);
            await PumpFor(400);
            Assert.Equal(MiniPlayerForm.LargeIcon, vm.Form);
            Assert.Null(ArtworkCache.TryGet(path, 3000, exact: true));
            _out.WriteLine(Line("after Full Artwork off (tall card)"));
        }
        finally { win.Close(); }
    }

    /// <summary>12-13 (seen on Linux with a 600x800 loop): Full Artwork put the animated cover in a
    /// square box, so a tall loop lost its top and bottom. The box takes the loop's own shape,
    /// as large as fits in the card.</summary>
    [Theory]
    [InlineData(347, 240, 1.0, 240, 240)]      // a square loop: the square, as before
    [InlineData(347, 240, 0.75, 180, 240)]     // 3:4: whole height, narrower
    [InlineData(240, 347, 0.75, 240, 320)]     // in a tall card: whole width
    [InlineData(347, 240, 16.0 / 9, 347, 195.1875)] // a wide loop: whole width
    [InlineData(347, 240, double.NaN, 240, 240)]    // shape unknown: the square
    public void FullArtwork_AnimatedBox_TakesTheLoopsShape(double w, double h, double aspect, double boxW, double boxH)
    {
        var (width, height) = MiniPlayerWindow.FullArtworkAnimatedBox(new Size(w, h), aspect);
        Assert.Equal(boxW, width, 3);
        Assert.Equal(boxH, height, 3);
        Assert.True(width <= w + 0.001 && height <= h + 0.001);
    }
}
