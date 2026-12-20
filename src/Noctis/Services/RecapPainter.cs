using Noctis.Helpers;
using SkiaSharp;

namespace Noctis.Services;

/// <summary>A moment of a recap story: slide <see cref="Slide"/> at <see cref="T"/> ms into it,
/// and, while the change from <see cref="From"/> runs, that slide at <see cref="FromT"/> + T.</summary>
public readonly record struct RecapFrame(int Slide, double T, int From = -1, double FromT = 0, int Direction = 1);

/// <summary>The player's own layer over the story (live only; never in an export): the progress
/// bars, the buttons, the song chip and the paused tag.</summary>
public sealed record RecapChrome(IReadOnlyList<double> Fills, bool Paused, bool Muted, double ClockMs, bool CanSaveVideo = false)
{
    /// <summary>The song chip's words instead of the song (muted, nothing playing, Exclusive Mode).</summary>
    public string? ChipNote { get; init; }
}

/// <summary>A piece of text the painter drew and the box it had to stay in, both in canvas pixels,
/// and the opacity it was drawn at (tests).</summary>
public readonly record struct RecapTextBox(string Text, SKRect Drawn, SKRect Allowed, float Alpha = 1);

/// <summary>
/// Draws a recap story slide at a moment: a pure function of (story, slide, time, size) onto a
/// Skia canvas, with no state between frames but the prepared <see cref="RecapAssets"/>. The live
/// player and the image export both call it, as the lyric card's preview and its clip share one
/// drawing (ShareCardRenderer). Look B, "Cover colours" (mockup 12-19): each slide over its
/// cover's blur with two colours taken from it, big rounded artwork, white type, slow soft motion;
/// the background cross-fades while the content slides sideways. Laid out on a 405 x 720 story
/// (the mockup's own units) scaled to the target (1080 x 1920 for an export).
/// </summary>
public static partial class RecapPainter
{
    public const float LogicalWidth = 405f, LogicalHeight = 720f;
    public const int ExportWidth = 1080, ExportHeight = 1920;

    // The mockup's curves (story.js EASE): soft for every entrance of look B, close for the exit.
    internal static readonly CubicBezierEase Soft = new(0.22, 0.8, 0.24, 1);
    internal static readonly CubicBezierEase Open = new(0.16, 1, 0.3, 1);
    internal static readonly CubicBezierEase Close = new(0.4, 0, 1, 1);

    /// <summary>Exit of the old slide, entrance of the new one, and the background fade (ms).</summary>
    public const double ExitMs = 300, EnterDelayMs = 240, EnterMs = 800, BackgroundFadeMs = 900;
    /// <summary>Reduced motion: every change is a plain cross-fade this long.</summary>
    public const double ReducedFadeMs = 300;

    /// <summary>How long a change of slide draws both slides.</summary>
    public static double TransitionMs(bool reduced) => reduced ? ReducedFadeMs : EnterDelayMs + EnterMs;

    /// <summary>Where a slide's motion is over (the pose an image export draws): its end.</summary>
    public static double BuiltPose(RecapStory story, int slide) =>
        slide >= 0 && slide < story.Slides.Count ? story.Slides[slide].Duration.TotalMilliseconds : 0;

    /// <summary>
    /// Draws <paramref name="frame"/> into a <paramref name="width"/> x <paramref name="height"/>
    /// area at the canvas origin. <paramref name="chrome"/> null: a clean picture (export).
    /// A landscape area (width / height of at least <see cref="WideAspect"/>) gets the wide
    /// layout: backdrops edge to edge, the slide on a 1280 x 720 stage, no chrome, no label.
    /// </summary>
    public static void Draw(SKCanvas canvas, RecapAssets assets, RecapFrame frame, float width, float height,
        bool reduced = false, RecapChrome? chrome = null, float cornerRadius = 0, List<RecapTextBox>? textLog = null)
    {
        var story = assets.Story;
        if (story.Slides.Count == 0 || width <= 0 || height <= 0) return;
        if (width / height >= WideAspect)
        {
            DrawWide(canvas, assets, frame, width, height, reduced, textLog);
            return;
        }
        var slide = Math.Clamp(frame.Slide, 0, story.Slides.Count - 1);
        var scale = Math.Min(width / LogicalWidth, height / LogicalHeight);
        canvas.Save();
        canvas.Translate((width - LogicalWidth * scale) / 2, (height - LogicalHeight * scale) / 2);
        canvas.Scale(scale);
        var full = new SKRect(0, 0, LogicalWidth, LogicalHeight);
        if (cornerRadius > 0) canvas.ClipRoundRect(new SKRoundRect(full, cornerRadius), antialias: true);

        using var ctx = new Ctx(canvas, assets, reduced, textLog);
        ctx.FillRect(full, new SKColor(0x11, 0x11, 0x11));

        var t = Math.Max(0, frame.T);
        var from = frame.From >= 0 && frame.From < story.Slides.Count && frame.From != slide ? frame.From : -1;
        var inChange = from >= 0 && t < TransitionMs(reduced);
        var dir = frame.Direction < 0 ? -1 : 1;

        if (inChange) DrawBackground(ctx, from, frame.FromT + t, 1);
        var bgIn = reduced ? Clamp01(t / ReducedFadeMs) : Soft.Ease(Clamp01(t / BackgroundFadeMs));
        DrawBackground(ctx, slide, t, (float)bgIn);

        if (inChange && t < (reduced ? ReducedFadeMs : ExitMs))
        {
            var p = reduced ? t / ReducedFadeMs : Close.Ease(t / ExitMs);
            using (ctx.Push((float)(1 - p), reduced ? 0 : (float)(-40 * dir * p), 0))
                DrawSlide(ctx, from, frame.FromT + t);
        }
        if (from >= 0)
        {
            double o, x = 0;
            if (reduced) o = Clamp01(t / ReducedFadeMs);
            else
            {
                var p = Soft.Ease(Clamp01((t - EnterDelayMs) / EnterMs));
                o = p;
                x = 40 * dir * (1 - p);
            }
            using (ctx.Push((float)o, (float)x, 0))
                DrawSlide(ctx, slide, t);
        }
        else
        {
            DrawSlide(ctx, slide, t);
        }

        DrawLabel(ctx, chrome != null);
        if (chrome != null) DrawChrome(ctx, slide, t, chrome);
        canvas.Restore();
    }

    /// <summary>Slide <paramref name="slide"/> in its built pose as a PNG (1080 x 1920 by default).</summary>
    public static byte[] RenderPng(RecapAssets assets, int slide, int width = ExportWidth, int height = ExportHeight)
    {
        using var bitmap = RenderBitmap(assets, new RecapFrame(slide, BuiltPose(assets.Story, slide)), width, height);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>A frame drawn into a new bitmap (export, tests).</summary>
    public static SKBitmap RenderBitmap(RecapAssets assets, RecapFrame frame, int width, int height, bool reduced = false,
        RecapChrome? chrome = null, List<RecapTextBox>? textLog = null)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);
        Draw(canvas, assets, frame, width, height, reduced, chrome, 0, textLog);
        canvas.Flush();
        return bitmap;
    }

    // ── Background ───────────────────────────────────────────────────────

    private static void DrawBackground(Ctx ctx, int slide, double t, float alpha)
    {
        if (alpha <= 0.001f) return;
        var story = ctx.A.Story;
        var look = ctx.A.Look(slide);
        var dur = story.Slides[slide].Duration.TotalMilliseconds;
        var full = new SKRect(0, 0, LogicalWidth, LogicalHeight);
        var bg = ctx.A.Background(slide);
        if (bg != null)
        {
            // The cover drifts in slowly over the whole slide (1.00 to 1.08, linear).
            var zoom = ctx.Reduced ? 1.08f : 1f + 0.08f * (float)Clamp01(t / dur);
            var w = LogicalWidth * zoom;
            var h = LogicalHeight * zoom;
            var dest = new SKRect((LogicalWidth - w) / 2, (LogicalHeight - h) / 2, (LogicalWidth + w) / 2, (LogicalHeight + h) / 2);
            ctx.Image(bg, dest, alpha);
        }
        else
        {
            // No cover: the slide's deep colour under its wash (a cover's backdrop has it baked in).
            ctx.FillRect(full, look.Deep, alpha);
            ctx.Gradient(full, new[] { look.Wash.WithAlpha(128), look.Wash.WithAlpha(128), look.Deep.WithAlpha(240) }, new[] { 0f, 0.4f, 1f }, alpha);
        }
    }

    private static void DrawSlide(Ctx ctx, int slide, double t)
    {
        var s = ctx.A.Story.Slides[slide];
        var look = ctx.A.Look(slide);
        ctx.Look = look;
        switch (s.Kind)
        {
            case RecapSlideKind.Opening: Opening(ctx, t, look); break;
            case RecapSlideKind.Minutes: Minutes(ctx, t, look); break;
            case RecapSlideKind.When: When(ctx, t, look); break;
            case RecapSlideKind.Genres: Genres(ctx, t, look); break;
            case RecapSlideKind.Artists: Artists(ctx, t, look); break;
            case RecapSlideKind.TopArtist: TopArtist(ctx, t, look); break;
            case RecapSlideKind.Songs: Songs(ctx, t, look); break;
            case RecapSlideKind.Album: Album(ctx, t, look, s.Duration.TotalMilliseconds); break;
            case RecapSlideKind.Discoveries: Discoveries(ctx, t, look); break;
            case RecapSlideKind.Quality: Quality(ctx, t, look); break;
            case RecapSlideKind.Compare: Compare(ctx, t, look); break;
            case RecapSlideKind.End: End(ctx, t, look); break;
            default: NotEnough(ctx, look); break;
        }
    }

    internal static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;
}
