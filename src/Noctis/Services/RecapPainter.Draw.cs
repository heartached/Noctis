using SkiaSharp;

namespace Noctis.Services;

public static partial class RecapPainter
{
    /// <summary>Start / End follow the reading direction; Left never flips (chart captions).</summary>
    internal enum Align { Start, Center, End, Left }

    /// <summary>An element's entrance at a moment: opacity, offset and scale.</summary>
    internal readonly record struct Fx(float O, float X, float Y, float S);

    /// <summary>
    /// An element entering from (<paramref name="o0"/>, <paramref name="x0"/>, <paramref name="y0"/>,
    /// <paramref name="s0"/>) to its place, starting <paramref name="start"/> ms into the slide.
    /// Reduced motion: already in place, only the opacity fades (at most 320 ms), as the mockup.
    /// </summary>
    internal static Fx In(Ctx ctx, double t, double start, double dur, float o0 = 0, float x0 = 0, float y0 = 0, float s0 = 1, Helpers.CubicBezierEase? ease = null)
    {
        if (ctx.Reduced)
        {
            var o = o0 >= 1 ? 1 : o0 + (1 - o0) * (float)Clamp01((t - start) / Math.Min(dur, 320));
            return new Fx(o, 0, 0, 1);
        }
        var p = (float)(ease ?? Soft).Ease(Clamp01((t - start) / dur));
        return new Fx(o0 + (1 - o0) * p, x0 * (1 - p), y0 * (1 - p), s0 + (1 - s0) * p);
    }

    /// <summary>A number counting up to <paramref name="to"/> with an ease-out (cubic), as the
    /// mockup's tick(); reduced motion shows the final value.</summary>
    internal static double Count(Ctx ctx, double t, double to, double start, double dur)
    {
        if (ctx.Reduced) return to;
        var p = Clamp01((t - start) / dur);
        return to * (1 - Math.Pow(1 - p, 3));
    }

    /// <summary>A bar growing from 0 to its length (scaleX / scaleY in the mockup).</summary>
    internal static float Grow(Ctx ctx, double t, double start, double dur) =>
        ctx.Reduced ? 1 : (float)Soft.Ease(Clamp01((t - start) / dur));

    private static readonly SKColor White = SKColors.White;
    internal static readonly SKColor Sub = new(255, 255, 255, 184);

    /// <summary>One frame's drawing state: the canvas, the assets, an opacity stack and a few paints.</summary>
    internal sealed class Ctx : IDisposable
    {
        public readonly SKCanvas C;
        public readonly RecapAssets A;
        public readonly RecapTexts X;
        public readonly bool Reduced;
        public float Alpha = 1f;
        /// <summary>The colours of the slide being drawn (a missing picture's placeholder takes them).</summary>
        public RecapLook Look;
        /// <summary>Wide layout: the pictures go in the text log too ("[picture]" or "[placeholder]"), for tests.</summary>
        public bool LogPictures;
        /// <summary>Wide layout: the whole screen in stage units (wider or taller than the stage).</summary>
        public SKRect Screen = new(0, 0, StageWidth, StageHeight);
        private readonly List<RecapTextBox>? _log;
        private readonly SKPaint _fill = new() { IsAntialias = true };
        private readonly SKPaint _text = new() { IsAntialias = true };
        private readonly SKPaint _image = new() { IsAntialias = true };
        private static readonly SKSamplingOptions Stretch = new(SKFilterMode.Linear, SKMipmapMode.None);

        public Ctx(SKCanvas canvas, RecapAssets assets, bool reduced, List<RecapTextBox>? log)
        {
            C = canvas;
            A = assets;
            X = assets.Texts;
            Reduced = reduced;
            _log = log;
        }

        public void Dispose()
        {
            _fill.Dispose();
            _text.Dispose();
            _image.Dispose();
        }

        public readonly struct Scope : IDisposable
        {
            private readonly Ctx _ctx;
            private readonly float _alpha;
            public Scope(Ctx ctx, float alpha) { _ctx = ctx; _alpha = alpha; }
            public void Dispose()
            {
                _ctx.C.Restore();
                _ctx.Alpha = _alpha;
            }
        }

        /// <summary>Opacity, offset and scale (about <paramref name="pivot"/>) for what is drawn until disposed.</summary>
        public Scope Push(float opacity, float dx, float dy, float scale = 1, SKPoint pivot = default)
        {
            var scope = new Scope(this, Alpha);
            C.Save();
            if (dx != 0 || dy != 0) C.Translate(dx, dy);
            if (scale != 1) C.Scale(scale, scale, pivot.X, pivot.Y);
            Alpha *= Math.Clamp(opacity, 0, 1);
            return scope;
        }

        public Scope Push(Fx fx, SKPoint pivot = default) => Push(fx.O, fx.X, fx.Y, fx.S, pivot);

        private SKColor Faded(SKColor c, float alpha = 1) => c.WithAlpha((byte)Math.Clamp(c.Alpha * Alpha * alpha, 0, 255));

        public void FillRect(SKRect r, SKColor color, float alpha = 1)
        {
            if (Alpha * alpha <= 0.002f) return;
            _fill.Shader = null;
            _fill.MaskFilter = null;
            _fill.Style = SKPaintStyle.Fill;
            _fill.Color = Faded(color, alpha);
            C.DrawRect(r, _fill);
        }

        public void FillRound(SKRect r, float radius, SKColor color, float alpha = 1)
        {
            if (Alpha * alpha <= 0.002f) return;
            _fill.Shader = null;
            _fill.MaskFilter = null;
            _fill.Style = SKPaintStyle.Fill;
            _fill.Color = Faded(color, alpha);
            C.DrawRoundRect(r, radius, radius, _fill);
        }

        /// <summary>A vertical gradient over <paramref name="r"/>.</summary>
        public void Gradient(SKRect r, SKColor[] colors, float[] stops, float alpha = 1)
        {
            if (Alpha * alpha <= 0.002f) return;
            var faded = new SKColor[colors.Length];
            for (var i = 0; i < colors.Length; i++) faded[i] = Faded(colors[i], alpha);
            using var shader = SKShader.CreateLinearGradient(new SKPoint(0, r.Top), new SKPoint(0, r.Bottom), faded, stops, SKShaderTileMode.Clamp);
            _fill.MaskFilter = null;
            _fill.Style = SKPaintStyle.Fill;
            _fill.Color = SKColors.White;
            _fill.Shader = shader;
            C.DrawRect(r, _fill);
            _fill.Shader = null;
        }

        /// <summary>A horizontal gradient over <paramref name="r"/>, running from x0 to x1 (clamped beyond).</summary>
        public void HGradient(SKRect r, float x0, float x1, SKColor[] colors, float[] stops)
        {
            if (Alpha <= 0.002f) return;
            var faded = new SKColor[colors.Length];
            for (var i = 0; i < colors.Length; i++) faded[i] = Faded(colors[i]);
            using var shader = SKShader.CreateLinearGradient(new SKPoint(x0, 0), new SKPoint(x1, 0), faded, stops, SKShaderTileMode.Clamp);
            _fill.MaskFilter = null;
            _fill.Style = SKPaintStyle.Fill;
            _fill.Color = SKColors.White;
            _fill.Shader = shader;
            C.DrawRect(r, _fill);
            _fill.Shader = null;
        }

        /// <summary>A stroked arc of <paramref name="sweep"/> degrees clockwise from the top, round ends
        /// (360: the whole circle).</summary>
        public void Ring(SKPoint centre, float radius, float stroke, SKColor color, float sweep)
        {
            if (Alpha <= 0.002f || sweep <= 0) return;
            _fill.Shader = null;
            _fill.MaskFilter = null;
            _fill.Style = SKPaintStyle.Stroke;
            _fill.StrokeWidth = stroke;
            _fill.StrokeCap = sweep >= 360 ? SKStrokeCap.Butt : SKStrokeCap.Round;
            _fill.Color = Faded(color);
            var oval = new SKRect(centre.X - radius, centre.Y - radius, centre.X + radius, centre.Y + radius);
            if (sweep >= 360) C.DrawOval(oval, _fill);
            else
            {
                using var path = new SKPath();
                path.AddArc(oval, -90, Math.Min(sweep, 359.9f));
                C.DrawPath(path, _fill);
            }
            _fill.Style = SKPaintStyle.Fill;
            _fill.StrokeCap = SKStrokeCap.Butt;
        }

        /// <summary>Adds a drawn box to the test log (stage units mapped to the canvas).</summary>
        public void Log(string text, SKRect drawn, SKRect allowed)
        {
            if (_log == null) return;
            var m = C.TotalMatrix;
            _log.Add(new RecapTextBox(text, m.MapRect(drawn), m.MapRect(allowed), Alpha));
        }

        /// <summary>A soft drop shadow under a rounded box (CSS box-shadow 0 dy blur): a blurred
        /// sprite made once per shape (<see cref="RecapAssets.ShadowSprite"/>), drawn stretched.
        /// Blurring a mask every frame cost more than the rest of a slide.</summary>
        /// <param name="exact">Under a see-through box: none of the shadow under it at all (a rounded
        /// clip; only for the one such box a slide has).</param>
        public void Shadow(SKRect r, float radius, float dy, float blur, byte alpha, bool exact = false)
        {
            if (Alpha <= 0.002f) return;
            var (sprite, pad) = A.ShadowSprite(r.Width, r.Height, radius, blur);
            var dest = new SKRect(r.Left - pad, r.Top - pad + dy, r.Right + pad, r.Bottom + pad + dy);
            _image.Shader = null;
            _image.Color = SKColors.White.WithAlpha((byte)Math.Clamp(alpha * Alpha, 0, 255));
            // Not under the box itself (as CSS box-shadow): the box covers it, and on a big cover
            // those hidden pixels were most of the shadow's cost. A plain rect clip, inside the
            // rounded corners, so the shadow around them stays.
            var inner = r;
            var inset = Math.Max(radius, Math.Min(r.Width, r.Height) * 0.15f);
            inner.Inflate(-inset, -inset);
            var clip = exact || (inner.Width > 8 && inner.Height > 8);
            if (clip)
            {
                C.Save();
                if (exact) C.ClipRoundRect(new SKRoundRect(r, radius), SKClipOperation.Difference, antialias: true);
                else C.ClipRect(inner, SKClipOperation.Difference, antialias: false);
            }
            C.DrawImage(sprite, dest, Stretch, _image);
            if (clip) C.Restore();
        }

        /// <summary>The frosted panel: white at 13 % with a faint inner line.</summary>
        public void Frost(SKRect r, float radius)
        {
            FillRound(r, radius, new SKColor(255, 255, 255, 33));
            if (Alpha <= 0.002f) return;
            _fill.Style = SKPaintStyle.Stroke;
            _fill.StrokeWidth = 1;
            _fill.Color = Faded(new SKColor(255, 255, 255, 26));
            var inner = r;
            inner.Inflate(-0.5f, -0.5f);
            C.DrawRoundRect(inner, radius - 0.5f, radius - 0.5f, _fill);
            _fill.Style = SKPaintStyle.Fill;
        }

        /// <summary>A small image drawn large (a blurred backdrop): no mipmaps needed.</summary>
        public void Image(SKImage image, SKRect dest, float alpha = 1)
        {
            if (Alpha * alpha <= 0.002f) return;
            _image.Shader = null;
            _image.Color = SKColors.White.WithAlpha((byte)Math.Clamp(255 * Alpha * alpha, 0, 255));
            C.DrawImage(image, dest, Stretch, _image);
        }

        /// <summary>
        /// A cover or portrait filling <paramref name="r"/> (object-fit: cover), rounded or round,
        /// zoomed about its centre; a missing one is a faint tile with the name's first letter.
        /// </summary>
        public void Picture(string? path, SKRect r, float radius, bool round = false, string? initialOf = null,
            float zoom = 1, float fx = 0.5f, float fy = 0.5f, SKRect? area = null)
        {
            if (Alpha <= 0.002f) return;
            var device = Math.Max(r.Width, r.Height) * zoom * Math.Abs(C.TotalMatrix.ScaleX);
            var image = A.Image(path, device);
            if (LogPictures && _log != null)
            {
                var mapped = C.TotalMatrix.MapRect(r);
                _log.Add(new RecapTextBox(image != null ? "[picture]" : "[placeholder]", mapped, mapped, Alpha));
            }
            if (image != null)
            {
                // The cover as the fill of the rounded shape (an image shader), not drawn through a
                // rounded clip: an anti-aliased clip makes Skia mask every pixel under it.
                // area: where the picture fills (the shape can be larger and cut by the caller).
                var fill = area ?? r;
                var src = RecapAssets.CoverSource(image.Width, image.Height, fill.Width / fill.Height, fx, fy);
                var dest = fill;
                if (zoom != 1)
                {
                    var w = fill.Width * zoom; var h = fill.Height * zoom;
                    dest = new SKRect(fill.MidX - w / 2, fill.MidY - h / 2, fill.MidX + w / 2, fill.MidY + h / 2);
                }
                var sx = dest.Width / src.Width;
                var sy = dest.Height / src.Height;
                var m = SKMatrix.CreateScaleTranslation(sx, sy, dest.Left - src.Left * sx, dest.Top - src.Top * sy);
                using var shader = image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Stretch, m);
                _image.Shader = shader;
                _image.Color = SKColors.White.WithAlpha((byte)Math.Clamp(255 * Alpha, 0, 255));
                if (round) C.DrawOval(r, _image);
                else if (radius > 0) C.DrawRoundRect(r, radius, radius, _image);
                else C.DrawRect(r, _image);
                _image.Shader = null;
            }
            else
            {
                Placeholder(r, round ? r.Width / 2 : radius, initialOf);
            }
        }

        /// <summary>
        /// No picture anywhere (not in the library, not online): a tile in the slide's own two
        /// colours (its wash to its deep tone, corner to corner) with the name's first letter, or
        /// a note when the name starts with no letter. Meant to look chosen, never an empty box.
        /// </summary>
        public void Placeholder(SKRect r, float radius, string? initialOf)
        {
            if (Alpha <= 0.002f) return;
            var look = Look;
            var wash = look.Wash.Alpha == 0 ? new SKColor(0x3A, 0x1C, 0x71) : look.Wash;
            var deep = look.Deep.Alpha == 0 ? new SKColor(0x12, 0x0A, 0x22) : look.Deep;
            var light = new SKColor((byte)Math.Min(255, wash.Red + 40), (byte)Math.Min(255, wash.Green + 40), (byte)Math.Min(255, wash.Blue + 40));
            using var shader = SKShader.CreateLinearGradient(new SKPoint(r.Left, r.Top), new SKPoint(r.Right, r.Bottom),
                new[] { Faded(light), Faded(deep) }, null, SKShaderTileMode.Clamp);
            _fill.MaskFilter = null;
            _fill.Style = SKPaintStyle.Fill;
            _fill.Color = SKColors.White;
            _fill.Shader = shader;
            C.DrawRoundRect(r, radius, radius, _fill);
            _fill.Shader = null;
            _fill.Style = SKPaintStyle.Stroke;
            _fill.StrokeWidth = Math.Max(1, r.Width / 200);
            _fill.Color = Faded(new SKColor(255, 255, 255, 30));
            var inner = r;
            inner.Inflate(-_fill.StrokeWidth / 2, -_fill.StrokeWidth / 2);
            C.DrawRoundRect(inner, Math.Max(0, radius - _fill.StrokeWidth / 2), Math.Max(0, radius - _fill.StrokeWidth / 2), _fill);
            _fill.Style = SKPaintStyle.Fill;
            var trimmed = initialOf?.Trim() ?? string.Empty;
            var initial = trimmed.Length > 0 && char.IsLetterOrDigit(trimmed[0]) ? char.ToUpperInvariant(trimmed[0]).ToString() : "♪";
            var size = r.Height * 0.44f;
            Text(initial, r.Left, r.MidY - size * 0.6f, r.Width, size, 700, new SKColor(255, 255, 255, 230), Align.Center, log: false);
        }

        // ── Text ─────────────────────────────────────────────────────────

        private SKPaint TextPaint(float size, int weight, SKColor color)
        {
            _text.Typeface = A.Face(weight);
            _text.TextSize = size;
            _text.Color = Faded(color);
            return _text;
        }

        public float Measure(string text, float size, int weight)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            if (A.Widths.TryGetValue((text, size, weight), out var known)) return known;
            _text.Typeface = A.Face(weight);
            _text.TextSize = size;
            var w = ShareCardRenderer.MeasureTextFallback(_text, text);
            if (A.Widths.Count > 20000) A.Widths.Clear();
            A.Widths[(text, size, weight)] = w;
            return w;
        }

        /// <summary>The text cut with an ellipsis to fit <paramref name="width"/> (cached).</summary>
        public string Fit(string text, float size, int weight, float width)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return A.Fitted.GetOrAdd((text, size, weight, width), k =>
            {
                var clean = ShareCardRenderer.SanitizeForRender(k.Item1);
                return ShareCardRenderer.Ellipsize(clean, k.Item4, s => Measure(s, k.Item2, k.Item3));
            });
        }

        /// <summary>The text in at most <paramref name="maxLines"/> lines of <paramref name="width"/>, the last cut (cached).</summary>
        public List<string> Lines(string text, float size, int weight, float width, int maxLines)
        {
            if (string.IsNullOrEmpty(text)) return new List<string>();
            return A.Wrapped.GetOrAdd((text + "\u0001" + maxLines, size, weight, width), _ =>
            {
                var clean = ShareCardRenderer.SanitizeForRender(text);
                var lines = ShareCardRenderer.WrapText(clean, width, s => Measure(s, size, weight));
                if (lines.Count > maxLines)
                {
                    var rest = string.Join(" ", lines.Skip(maxLines - 1));
                    lines = lines.Take(maxLines - 1).ToList();
                    lines.Add(ShareCardRenderer.Ellipsize(rest, width, s => Measure(s, size, weight)));
                }
                return lines;
            });
        }

        /// <summary>The largest size from <paramref name="max"/> down to <paramref name="min"/> (2 px
        /// steps) at which the text fits on one line, as the mockup's fit().</summary>
        public float FitSize(string text, int weight, float max, float min, float width) =>
            A.FitSizes.GetOrAdd((text, weight, max * 1000 + min, width), _ =>
            {
                var clean = ShareCardRenderer.SanitizeForRender(text);
                var size = max;
                while (size > min && Measure(clean, size, weight) > width + 1) size -= 2;
                return Math.Max(size, min);
            });

        /// <summary>
        /// One line of text in a box (x, width) with its line box's top at <paramref name="top"/>,
        /// cut to fit. Start follows the reading direction (right in a right-to-left language).
        /// Returns the drawn width.
        /// </summary>
        public float Text(string text, float x, float top, float width, float size, int weight, SKColor color,
            Align align = Align.Start, float lineHeight = 1.21f, bool log = true, bool cut = true)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            var shown = cut ? Fit(text, size, weight, width) : ShareCardRenderer.SanitizeForRender(text);
            var w = Measure(shown, size, weight);
            if (Alpha <= 0.002f) return w;
            var a = align;
            if (X.RightToLeft && a is Align.Start or Align.End) a = a == Align.Start ? Align.End : Align.Start;
            var left = a switch
            {
                Align.Center => x + (width - w) / 2,
                Align.End => x + width - w,
                _ => x,
            };
            var baseline = top + (lineHeight - 1.21f) / 2 * size + 0.97f * size;
            ShareCardRenderer.DrawTextFallback(C, shown, left, baseline, TextPaint(size, weight, color));
            if (log && _log != null)
            {
                var m = C.TotalMatrix;
                _log.Add(new RecapTextBox(shown,
                    m.MapRect(new SKRect(left, top, left + w, top + size * lineHeight)),
                    m.MapRect(new SKRect(x, top, x + width, top + size * lineHeight)), Alpha));
            }
            return w;
        }

        /// <summary>Several lines from <see cref="Lines"/>; returns the height used.</summary>
        public float Block(string text, float x, float top, float width, float size, int weight, SKColor color,
            int maxLines, float lineHeight = 1.21f, Align align = Align.Start)
        {
            var lines = Lines(text, size, weight, width, maxLines);
            for (var i = 0; i < lines.Count; i++)
                Text(lines[i], x, top + i * size * lineHeight, width, size, weight, color, align, lineHeight);
            return lines.Count * size * lineHeight;
        }

        /// <summary>
        /// A title whose words rise in one after another (the mockup's words()): word i fades in
        /// from <paramref name="y0"/> px below at <paramref name="start"/> + 60 ms x i. A line in a
        /// right-to-left script moves as one piece, its words staying in their order.
        /// </summary>
        public void Words(string text, float x, float top, float width, float size, int weight, SKColor color,
            double t, double start, double dur, float y0, Align align = Align.Start, float lineHeight = 1.21f)
        {
            if (string.IsNullOrEmpty(text)) return;
            var shown = Fit(text, size, weight, width);
            var words = shown.Split(' ');
            if (words.Length == 1 || X.RightToLeft || HasRightToLeft(shown))
            {
                using (Push(In(this, t, start, dur, 0, 0, y0)))
                    Text(shown, x, top, width, size, weight, color, align, lineHeight);
                return;
            }
            var space = Measure(" ", size, weight);
            var total = Measure(shown, size, weight);
            var left = align == Align.Center ? x + (width - total) / 2 : align == Align.End ? x + width - total : x;
            var pen = left;
            for (var i = 0; i < words.Length; i++)
            {
                var ww = Measure(words[i], size, weight);
                using (Push(In(this, t, start + i * 60, dur, 0, 0, y0)))
                    Text(words[i], pen, top, ww + 1, size, weight, color, Align.Start, lineHeight, cut: false);
                pen += ww + space;
            }
            if (_log != null)
            {
                var m = C.TotalMatrix;
                _log.Add(new RecapTextBox(shown, m.MapRect(new SKRect(left, top, left + total, top + size * lineHeight)),
                    m.MapRect(new SKRect(x, top, x + width, top + size * lineHeight)), Alpha));
            }
        }

        private static bool HasRightToLeft(string text)
        {
            foreach (var ch in text)
                if (char.IsLetter(ch) && Helpers.RightToLeftScript.IsLetter(ch)) return true;
            return false;
        }

        /// <summary>A row of pills (the mockup's flex-wrap chips) from (x, y) in <paramref name="width"/>;
        /// each fades up in turn from <paramref name="start"/>. Returns the height used.</summary>
        public float Chips(IReadOnlyList<string> chips, float x, float y, float width, float height, float pad, float size,
            double t, double start, double stagger, bool centred = false, IReadOnlyList<string>? dimTails = null)
        {
            const float gap = 8;
            var rows = new List<List<(int I, float W)>> { new() };
            float rowW = 0;
            for (var i = 0; i < chips.Count; i++)
            {
                var label = chips[i] + (dimTails != null && dimTails[i].Length > 0 ? " " + dimTails[i] : string.Empty);
                var w = Math.Min(width, Measure(label, size, 600) + pad * 2);
                if (rows[^1].Count > 0 && rowW + gap + w > width) { rows.Add(new()); rowW = 0; }
                rowW += (rows[^1].Count > 0 ? gap : 0) + w;
                rows[^1].Add((i, w));
            }
            var cy = y;
            foreach (var row in rows)
            {
                var total = row.Sum(r => r.W) + gap * (row.Count - 1);
                var cx = centred ? x + (width - total) / 2 : X.RightToLeft ? x + width - total : x;
                foreach (var (i, w) in row)
                {
                    using (Push(In(this, t, start + i * stagger, 800, 0, 0, 8)))
                    {
                        var r = new SKRect(cx, cy, cx + w, cy + height);
                        Frost(r, height / 2);
                        var top = cy + (height - size * 1.21f) / 2;
                        if (dimTails != null && dimTails[i].Length > 0)
                        {
                            var headW = Measure(chips[i] + " ", size, 600);
                            var tailW = Measure(dimTails[i], size, 600);
                            var lx = X.RightToLeft ? cx + pad + tailW : cx + pad;
                            Text(chips[i], lx, top, headW, size, 600, White, Align.Start, log: false, cut: false);
                            Text(dimTails[i], X.RightToLeft ? cx + pad : cx + pad + headW, top, tailW + 1, size, 600, Sub, Align.Start, log: false, cut: false);
                        }
                        else
                        {
                            Text(chips[i], cx + pad, top, w - pad * 2, size, 600, White, Align.Center);
                        }
                    }
                    cx += w + gap;
                }
                cy += height + gap;
            }
            return cy - y - gap;
        }
    }
}
