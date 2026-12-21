using Noctis.Helpers;
using SkiaSharp;

namespace Noctis.Services;

/// <summary>A moment of a recap story: slide <see cref="Slide"/> at <see cref="T"/> ms into it,
/// and, while the change from <see cref="From"/> runs, that slide at <see cref="FromT"/> + T.</summary>
public readonly record struct RecapFrame(int Slide, double T, int From = -1, double FromT = 0, int Direction = 1);

/// <summary>A piece of text the painter drew and the box it had to stay in, both in canvas pixels,
/// and the opacity it was drawn at (tests).</summary>
public readonly record struct RecapTextBox(string Text, SKRect Drawn, SKRect Allowed, float Alpha = 1);

/// <summary>
/// Draws a recap story slide at a moment: a pure function of (story, slide, time, size) onto a
/// Skia canvas, with no state between frames but the prepared <see cref="RecapAssets"/>. The live
/// window and every export (the images and the video) call it, so a saved picture is what the
/// screen shows: the "bands" look (12-20), every slide composed on a 1280 x 720 stage fitted and
/// centred in the area, its backdrop edge to edge (RecapPainter.Wide.cs). An export is
/// 1920 x 1080, as a full-screen window on an HD screen.
/// </summary>
public static partial class RecapPainter
{
    public const int ExportWidth = 1920, ExportHeight = 1080;

    // The mockup's curves: soft for the backdrop's fade and the sweep, open for the entrances.
    internal static readonly CubicBezierEase Soft = new(0.22, 0.8, 0.24, 1);
    internal static readonly CubicBezierEase Open = new(0.16, 1, 0.3, 1);

    /// <summary>The first slide's backdrop fading in from the dark (ms).</summary>
    public const double BackgroundFadeMs = 900;
    /// <summary>Reduced motion: every change is a plain cross-fade this long.</summary>
    public const double ReducedFadeMs = 300;

    /// <summary>
    /// Where every slide's own entrances are over: the latest ends about 2,850 ms in (the
    /// opening's dates rise from 780 + 1,250 ms over 800 ms; the rings close by 2,780 ms, the top
    /// artist's twelfth month row by about 2,800 ms). A saved image draws this moment, and a step
    /// taken while paused lands here (<see cref="ViewModels.RecapPlayback.Settled"/>).
    /// </summary>
    public const double SettledMs = 3200;

    /// <summary>The moment of slide <paramref name="slide"/> an image export draws: built, every
    /// entrance over (<see cref="SettledMs"/>, or the slide's end if it is shorter).</summary>
    public static double BuiltPose(RecapStory story, int slide) =>
        slide >= 0 && slide < story.Slides.Count ? Math.Min(story.Slides[slide].Duration.TotalMilliseconds, SettledMs) : 0;

    /// <summary>
    /// Draws <paramref name="frame"/> into a <paramref name="width"/> x <paramref name="height"/>
    /// area at the canvas origin: backdrops edge to edge, the slide on a 1280 x 720 stage fitted
    /// and centred (a portrait or square area keeps the stage whole, the backdrop around it).
    /// <paramref name="pictures"/>: where the pictures made once at this size are kept (null: the
    /// live window's own, <see cref="RecapAssets.Live"/>; an export brings its own).
    /// </summary>
    public static void Draw(SKCanvas canvas, RecapAssets assets, RecapFrame frame, float width, float height,
        bool reduced = false, List<RecapTextBox>? textLog = null, RecapAssets.ScreenPictures? pictures = null)
    {
        var story = assets.Story;
        if (story.Slides.Count == 0 || width <= 0 || height <= 0) return;
        DrawWide(canvas, assets, frame, width, height, reduced, textLog, pictures ?? assets.Live);
    }

    /// <summary>Slide <paramref name="slide"/> in its built pose as a PNG (1920 x 1080 by default).</summary>
    public static byte[] RenderPng(RecapAssets assets, int slide, int width = ExportWidth, int height = ExportHeight,
        RecapAssets.ScreenPictures? pictures = null)
    {
        using var bitmap = RenderBitmap(assets, new RecapFrame(slide, BuiltPose(assets.Story, slide)), width, height, pictures: pictures);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>A frame drawn into a new bitmap (export, tests).</summary>
    public static SKBitmap RenderBitmap(RecapAssets assets, RecapFrame frame, int width, int height, bool reduced = false,
        List<RecapTextBox>? textLog = null, RecapAssets.ScreenPictures? pictures = null)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);
        Draw(canvas, assets, frame, width, height, reduced, textLog, pictures);
        canvas.Flush();
        return bitmap;
    }

    internal static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;
}
