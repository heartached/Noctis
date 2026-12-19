using SkiaSharp;

namespace Noctis.Services;

// The player's layer over the story (live only) and the label every picture carries.
public static partial class RecapPainter
{
    /// <summary>The top-right buttons, right to left: 0 close, 1 replay, 2 mute, 3 play / pause (story units).</summary>
    public static SKRect ControlButtonRect(int fromRight) => SKRect.Create(LogicalWidth - 12 - 30 - fromRight * 34, 22, 30, 30);

    private static readonly Lazy<SKPath> PlayIcon = new(() => SKPath.ParseSvgPathData("M8 5.5v13a1 1 0 0 0 1.5.86l10.2-6.5a1 1 0 0 0 0-1.72L9.5 4.64A1 1 0 0 0 8 5.5z"));
    private static readonly Lazy<SKPath> SpeakerIcon = new(() => SKPath.ParseSvgPathData("M4 9.5h3.5L12 5.5v13l-4.5-4H4z"));
    private static readonly Lazy<SKPath> WavesIcon = new(() => SKPath.ParseSvgPathData("M15.5 9a4 4 0 0 1 0 6M18.3 6.5a7.5 7.5 0 0 1 0 11"));
    private static readonly Lazy<SKPath> MutedIcon = new(() => SKPath.ParseSvgPathData("M16 9.5l5 5M21 9.5l-5 5"));
    private static readonly Lazy<SKPath> ReplayIcon = new(() => SKPath.ParseSvgPathData("M4.5 12a7.5 7.5 0 1 0 2.2-5.3M4.5 4.5v4h4"));
    private static readonly Lazy<SKPath> CloseIcon = new(() => SKPath.ParseSvgPathData("M6.5 6.5l11 11M17.5 6.5l-11 11"));

    /// <summary>"Afterglow 2026" at the top left: on screen beside the buttons, alone in a picture.</summary>
    private static void DrawLabel(Ctx ctx, bool live)
    {
        var width = live ? LogicalWidth - 14 - 12 - 4 * 34 - 4 : LogicalWidth - 28;
        using (ctx.Push(0.85f, 0, 0))
            ctx.Text(ctx.X.Label, 14, 37 - 12.5f * 1.21f / 2, width, 12.5f, 600, SKColors.White);
    }

    private static void DrawChrome(Ctx ctx, int slide, double t, RecapChrome chrome)
    {
        var story = ctx.A.Story;
        var rtl = ctx.X.RightToLeft;

        // Progress: one segment per slide, filling over the slide's time.
        var n = Math.Max(1, chrome.Fills.Count);
        var seg = (LogicalWidth - 24 - 3 * (n - 1)) / n;
        for (var i = 0; i < chrome.Fills.Count; i++)
        {
            var k = rtl ? n - 1 - i : i;
            var r = SKRect.Create(12 + k * (seg + 3), 10, seg, 3);
            ctx.FillRound(r, 1.5f, new SKColor(255, 255, 255, 71));
            var f = (float)Clamp01(chrome.Fills[i]);
            if (f <= 0) continue;
            var w = seg * f;
            ctx.FillRound(rtl ? SKRect.Create(r.Right - w, r.Top, w, 3) : SKRect.Create(r.Left, r.Top, w, 3), 1.5f, SKColors.White);
        }

        // Buttons (the view lays its own hit areas over them).
        for (var k = 0; k < 4; k++)
        {
            var r = ControlButtonRect(k);
            ctx.FillRound(r, 15, new SKColor(255, 255, 255, 41));
            using (ctx.Push(1, 0, 0))
            {
                ctx.C.Translate(r.Left + 7.5f, r.Top + 7.5f);
                ctx.C.Scale(15f / 24f);
                switch (k)
                {
                    case 0: Stroke(ctx, CloseIcon.Value, 2.2f); break;
                    case 1: Stroke(ctx, ReplayIcon.Value, 2.1f); break;
                    case 2:
                        FillPath(ctx, SpeakerIcon.Value);
                        Stroke(ctx, chrome.Muted ? MutedIcon.Value : WavesIcon.Value, 2f);
                        break;
                    default:
                        if (chrome.Paused) FillPath(ctx, PlayIcon.Value);
                        else
                        {
                            ctx.FillRound(SKRect.Create(6, 5, 4, 14), 1, SKColors.White);
                            ctx.FillRound(SKRect.Create(14, 5, 4, 14), 1, SKColors.White);
                        }
                        break;
                }
            }
        }

        var kind = story.Slides[slide].Kind;
        // The song this slide would play: a chip at the bottom (dimmed when muted).
        if (story.Slides[slide].Clip is { } clip && kind != RecapSlideKind.End)
        {
            using (ctx.Push(chrome.Muted ? 0.42f : 1f, 0, 0))
            {
                // A note (muted, nothing playing, Exclusive Mode) takes the title's place; muted
                // still names the song after it.
                var note = chrome.ChipNote;
                var title = note != null ? ctx.Fit(note, 12, 600, 270) : ctx.Fit(clip.Title, 12, 600, 180);
                var titleW = ctx.Measure(title, 12, 600);
                var second = note == null ? clip.Artist : chrome.Muted ? clip.Title : string.Empty;
                var artist = ctx.Fit(second, 12, 500, Math.Max(0, 300 - 50 - titleW));
                var artistW = ctx.Measure(artist, 12, 500);
                var w = Math.Min(300, 10 + 14 + 8 + titleW + (artistW > 0 ? 4 + artistW : 0) + 12);
                var r = SKRect.Create(rtl ? LogicalWidth - 14 - w : 14, LogicalHeight - 14 - 30, w, 30);
                ctx.FillRound(r, 15, new SKColor(0, 0, 0, 71));
                var eqX = rtl ? r.Right - 10 - 14 : r.Left + 10;
                for (var b = 0; b < 4; b++)
                {
                    var still = chrome.Muted || chrome.Paused || ctx.Reduced || note != null;
                    var level = chrome.Muted ? 0.22 : still ? 0.6 : 0.2 + 0.8 * (0.5 + 0.5 * Math.Sin(chrome.ClockMs / (320 + b * 70) + b * 1.7));
                    var h = 12 * (float)level;
                    ctx.FillRound(SKRect.Create(eqX + b * 4.5f, r.MidY + 6 - h, 2.5f, h), 1, SKColors.White);
                }
                var textTop = r.MidY - 12 * 1.21f / 2;
                if (rtl)
                {
                    ctx.Text(title, eqX - 8 - titleW, textTop, titleW + 1, 12, 600, SKColors.White, Align.Center, log: false, cut: false);
                    ctx.Text(artist, eqX - 8 - titleW - 4 - artistW, textTop, artistW + 1, 12, 500, new SKColor(255, 255, 255, 173), Align.Center, log: false, cut: false);
                }
                else
                {
                    ctx.Text(title, r.Left + 32, textTop, titleW + 1, 12, 600, SKColors.White, Align.Start, log: false, cut: false);
                    ctx.Text(artist, r.Left + 32 + titleW + 4, textTop, artistW + 1, 12, 500, new SKColor(255, 255, 255, 173), Align.Start, log: false, cut: false);
                }
            }
        }

        if (chrome.Paused)
        {
            var w = ctx.Measure(ctx.X.Paused, 11.5f, 600) + 22;
            // In the header row, between the name and the buttons: at 60 it sat on the slide's
            // headline (seen live 12-19, "Close behind" under the badge).
            var r = SKRect.Create((LogicalWidth - w) / 2, 25, w, 24);
            ctx.FillRound(r, 12, new SKColor(0, 0, 0, 128));
            ctx.Text(ctx.X.Paused, r.Left, r.Top + (24 - 11.5f * 1.21f) / 2, w, 11.5f, 600, SKColors.White, Align.Center, log: false);
        }

        // The end card's actions, entering after the card.
        if (kind == RecapSlideKind.End)
        {
            var labels = new[] { ctx.X.SaveImage, ctx.X.SaveVideo, ctx.X.Copy, ctx.X.Replay };
            for (var i = 0; i < 4; i++)
            {
                var r = EndButtonRect(i);
                var enabled = i != 1 || chrome.CanSaveVideo;
                using (ctx.Push(In(ctx, t, 700 + i * 70, 450, 0, 0, 10, 1, Open)))
                using (ctx.Push(enabled ? 1f : 0.45f, 0, 0))
                {
                    ctx.FillRound(r, 21, i == 0 ? SKColors.White : new SKColor(255, 255, 255, 41));
                    ctx.Text(labels[i], r.Left + 10, r.Top + (42 - 13 * 1.21f) / 2, r.Width - 20, 13, 600,
                        i == 0 ? new SKColor(0x15, 0x15, 0x15) : SKColors.White, Align.Center, log: false);
                }
            }
        }
    }

    private static void FillPath(Ctx ctx, SKPath path)
    {
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White.WithAlpha((byte)(255 * ctx.Alpha)) };
        ctx.C.DrawPath(path, paint);
    }

    private static void Stroke(Ctx ctx, SKPath path, float width)
    {
        using var paint = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = width, StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round, Color = SKColors.White.WithAlpha((byte)(255 * ctx.Alpha)),
        };
        ctx.C.DrawPath(path, paint);
    }
}
