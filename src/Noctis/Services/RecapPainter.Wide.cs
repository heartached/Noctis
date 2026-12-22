using SkiaSharp;

namespace Noctis.Services;

// The story's one layout (12-20b, the full-screen "Wrapped"), look "bands" (the owner's mockup
// 12-20, mockups-1220-statistics/wrapped.*): backdrops edge to edge and every slide composed on a
// 1280 x 720 stage fitted and centred in the area (a portrait or square area, a rotated screen,
// keeps the stage whole with the backdrop above and below); the top artists' bands, the opening's
// cover rows and the change's sweep run over the whole width. Nothing of the window's controls is
// painted: they sit in the corners, so the stage's top 76 and bottom 88 units stay empty, and an
// export is a clean picture.
// A change of slide: five bands sweep across from alternating sides in the new slide's colour, the
// slides cross-fade under them from 400 ms, and the new slide's parts rise in from 780 ms.
public static partial class RecapPainter
{
    public const float StageWidth = 1280f, StageHeight = 720f;
    /// <summary>Stage bands kept free for the window's controls (top: progress, close; bottom: the
    /// play buttons).</summary>
    public const float StageTopBand = 76f, StageBottomBand = 88f;

    /// <summary>The content box between the controls' bands (the mockup's .in: 76 64 88).</summary>
    private const float IL = 64, IW = 1152, IR = IL + IW, IT = StageTopBand, IB = StageHeight - StageBottomBand;
    private const float IMid = (IT + IB) / 2;

    /// <summary>The change: the bands' sweep (each 820 ms, 50 ms apart), the swap of the slides
    /// under them at 400 ms (a 500 ms cross-fade), the whole change over at 1020 ms.</summary>
    public const double WipeBandMs = 820, WipeStaggerMs = 50, WipeSwapMs = 400, WipeFadeMs = 500;
    public const double WideChangeMs = WipeBandMs + 4 * WipeStaggerMs;
    /// <summary>When a slide's parts start rising in (the mockup: 380 ms after the swap).</summary>
    public const double WideEnterMs = WipeSwapMs + 380;

    /// <summary>The opening's cover rows: tile and gap in stage units; a full drift is 1250 units in 46 s.</summary>
    internal const float OpeningTile = 236, OpeningGap = 14;
    private const double DriftUnits = 1250, DriftMs = 46000;
    /// <summary>The longest a slide's own clock runs (its length plus a change out of it).</summary>
    private const double LongestSlideMs = 9000 + WideChangeMs;

    private static readonly SKColor Ink = new(0x11, 0x11, 0x11);

    /// <summary>How long a change of slide draws both slides in the wide layout.</summary>
    public static double WideTransitionMs(bool reduced) => reduced ? ReducedFadeMs : WideChangeMs;

    /// <summary>Where the stage sits in a <paramref name="width"/> x <paramref name="height"/> area (canvas pixels).</summary>
    public static SKRect StageRect(float width, float height)
    {
        var scale = Math.Min(width / StageWidth, height / StageHeight);
        var left = (width - StageWidth * scale) / 2;
        var top = (height - StageHeight * scale) / 2;
        return new SKRect(left, top, left + StageWidth * scale, top + StageHeight * scale);
    }

    private static void DrawWide(SKCanvas canvas, RecapAssets assets, RecapFrame frame, float width, float height,
        bool reduced, List<RecapTextBox>? textLog, RecapAssets.ScreenPictures pictures)
    {
        var story = assets.Story;
        var slide = Math.Clamp(frame.Slide, 0, story.Slides.Count - 1);
        using var ctx = new Ctx(canvas, assets, reduced, textLog) { LogPictures = true, Pictures = pictures };
        var screen = new SKRect(0, 0, width, height);
        ctx.FillRect(screen, Ink);
        var stage = StageRect(width, height);
        var k = stage.Width / StageWidth;
        ctx.Screen = new SKRect(-stage.Left / k, -stage.Top / k, (width - stage.Left) / k, (height - stage.Top) / k);

        var t = Math.Max(0, frame.T);
        var from = frame.From >= 0 && frame.From < story.Slides.Count && frame.From != slide ? frame.From : -1;
        if (from < 0)
        {
            // The story's first slide (or a paused step): its backdrop fades in from the dark.
            var a = reduced ? Clamp01(t / ReducedFadeMs) : Soft.Ease(Clamp01(t / BackgroundFadeMs));
            WideWhole(ctx, slide, t, (float)a, screen, stage, slide, -1);
            return;
        }
        if (reduced)
        {
            // A plain cross-fade, both slides built.
            if (t < ReducedFadeMs) WideWhole(ctx, from, frame.FromT + t, 1, screen, stage, slide, from);
            WideWhole(ctx, slide, t, (float)Clamp01(t / ReducedFadeMs), screen, stage, slide, from);
            return;
        }
        if (t < WipeSwapMs + WipeFadeMs) WideWhole(ctx, from, frame.FromT + t, 1, screen, stage, slide, from);
        var f = Clamp01((t - WipeSwapMs) / WipeFadeMs);
        if (f > 0) WideWhole(ctx, slide, t, (float)f, screen, stage, slide, from);
        if (t < WideChangeMs) Wipe(ctx, t, screen, assets.WipeColor(slide));
    }

    /// <summary>A slide whole: its backdrop over the screen, its content on the stage, at <paramref name="alpha"/>.</summary>
    private static void WideWhole(Ctx ctx, int slide, double t, float alpha, SKRect screen, SKRect stage, int current, int from)
    {
        if (alpha <= 0.001f) return;
        WideBackdrop(ctx, slide, t, alpha, screen, current, from);
        ctx.C.Save();
        ctx.C.Translate(stage.Left, stage.Top);
        ctx.C.Scale(stage.Width / StageWidth);
        using (ctx.Push(alpha, 0, 0))
            DrawWideSlide(ctx, slide, t);
        ctx.C.Restore();
    }

    /// <summary>
    /// The change's sweep (the mockup's #wipe): five bands a fifth of the screen tall, each coming
    /// in from its side (the first from the left, then alternating), covering from 45 % to 55 % of
    /// its 820 ms and leaving to the other side; each starts 50 ms after the one above.
    /// </summary>
    private static void Wipe(Ctx ctx, double t, SKRect screen, SKColor color)
    {
        for (var i = 0; i < 5; i++)
        {
            var x = WipeBandX(t, i);
            if (x is null) continue;
            ctx.FillRect(SKRect.Create(screen.Left + x.Value * screen.Width, screen.Top + i * 0.2f * screen.Height, screen.Width, 0.202f * screen.Height), color);
        }
    }

    /// <summary>Band <paramref name="i"/>'s offset as a share of the screen width at <paramref name="t"/>
    /// ms into a change; null before it starts and after it left.</summary>
    internal static float? WipeBandX(double t, int i)
    {
        var p = (t - i * WipeStaggerMs) / WipeBandMs;
        if (p <= 0 || p >= 1) return null;
        double x;
        if (p < 0.45) x = -1.01 * (1 - Soft.Ease(p / 0.45));
        else if (p <= 0.55) x = 0;
        else x = 1.01 * Soft.Ease((p - 0.55) / 0.45);
        return (float)(i % 2 == 1 ? -x : x);
    }

    /// <summary>
    /// A slide's backdrop over the whole screen: its blurred cover plate, made once at the screen's
    /// own pixel size and copied 1 : 1, panning slowly sideways in whole pixels over the slide (a
    /// blur shows no steps). No blur and no stretch per frame: a stretched plate cost about 30 ms
    /// of a 2560 x 1440 raster frame.
    /// </summary>
    private static void WideBackdrop(Ctx ctx, int slide, double t, float alpha, SKRect screen, int current, int from)
    {
        if (alpha <= 0.001f) return;
        var story = ctx.A.Story;
        var dur = Math.Max(1, story.Slides[slide].Duration.TotalMilliseconds);
        var m = ctx.C.TotalMatrix;
        var dw = (int)Math.Round(screen.Width * m.ScaleX);
        var dh = (int)Math.Round(screen.Height * m.ScaleY);
        var keep = new[] { current - 1, current, current + 1, from };
        var image = m.SkewX == 0 && m.SkewY == 0 && m.ScaleX > 0 && m.ScaleY > 0
            ? ctx.Pictures.ScreenBackdrop(slide, dw, dh, current + 1, keep)
            : null;
        if (image == null)
        {
            // No screen-sized copy (no picture at all, or an odd transform): the plate stretched.
            var plate = ctx.A.ScreenSource(slide);
            if (plate == null) return;
            var (pw, ph) = RecapAssets.ScreenSize((int)Math.Ceiling(screen.Width), (int)Math.Ceiling(screen.Height));
            ctx.Image(plate, SKRect.Create(-(pw - screen.Width) / 2, -(ph - screen.Height) / 2, pw, ph), alpha);
            return;
        }
        // Pans from a quarter to three quarters of the spare width over the slide; centred when reduced.
        var spareX = image.Width - dw;
        var spareY = image.Height - dh;
        var pan = ctx.Reduced ? 0.5 : 0.25 + 0.5 * Clamp01(t / dur);
        var x = -(int)Math.Round(spareX * pan);
        var y = -spareY / 2;
        ctx.C.Save();
        ctx.C.SetMatrix(SKMatrix.CreateTranslation((float)Math.Round(m.TransX), (float)Math.Round(m.TransY)));
        ctx.Image(image, SKRect.Create(x, y, image.Width, image.Height), alpha);
        ctx.C.Restore();
    }

    private static void DrawWideSlide(Ctx ctx, int slide, double t)
    {
        var s = ctx.A.Story.Slides[slide];
        var look = ctx.A.Look(slide);
        ctx.Look = look;
        switch (s.Kind)
        {
            case RecapSlideKind.Opening: WOpening(ctx, t); break;
            case RecapSlideKind.Minutes: WMinutes(ctx, t); break;
            case RecapSlideKind.Artists: WArtists(ctx, t); break;
            case RecapSlideKind.TopArtist: WTopArtist(ctx, t); break;
            case RecapSlideKind.Songs: WSongs(ctx, t); break;
            case RecapSlideKind.Album: WAlbum(ctx, t); break;
            case RecapSlideKind.Genres: WGenres(ctx, t); break;
            case RecapSlideKind.Milestones: WMilestones(ctx, t); break;
            case RecapSlideKind.Quality: WQuality(ctx, t, look); break;
            case RecapSlideKind.End: WEnd(ctx, t); break;
            default: WNotEnough(ctx, look); break;
        }
    }

    // ── Shared pieces ────────────────────────────────────────────────────

    /// <summary>A box mirrored on the stage in a right-to-left language.</summary>
    private static float Mx(Ctx ctx, float left, float width) => ctx.X.RightToLeft ? StageWidth - left - width : left;

    /// <summary>The mockup's entrance (.e): a 22 unit rise and a fade over 800 ms on its out-curve,
    /// <paramref name="d"/> ms after the slide's parts start (<see cref="WideEnterMs"/>).</summary>
    internal static Fx E(Ctx ctx, double t, double d) => In(ctx, t, WideEnterMs + d, 800, 0, 0, 22, 1, Open);

    /// <summary>0-1 along the out-curve from <paramref name="start"/> (growth of bars, rings, bands); 1 when reduced.</summary>
    private static float Out(Ctx ctx, double t, double start, double dur) =>
        ctx.Reduced ? 1 : (float)Open.Ease(Clamp01((t - start) / dur));

    /// <summary>A figure counting up (the mockup's count(): from 500 ms after the swap, 1.5 s, quartic out).</summary>
    internal static double CountUp(Ctx ctx, double t, double to)
    {
        if (ctx.Reduced) return to;
        var p = Clamp01((t - (WipeSwapMs + 500)) / 1500);
        return to * (1 - Math.Pow(1 - p, 4));
    }

    /// <summary>The slide's title: the app's white pill with dark type (36 tall, 15 bold).</summary>
    private static float WPill(Ctx ctx, string text, float left, float top, double t, double d, bool centred = false)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        const float h = 36, pad = 17, size = 15;
        var w = Math.Min(ctx.Measure(ShareCardRenderer.SanitizeForRender(text), size, 700) + pad * 2 + 1, IW);
        var x = centred ? left - w / 2 : Mx(ctx, left, w);
        using (ctx.Push(E(ctx, t, d)))
        {
            ctx.FillRound(SKRect.Create(x, top, w, h), h / 2, SKColors.White);
            ctx.Text(text, x + pad, top + (h - size * 1.21f) / 2, w - pad * 2, size, 700, Ink, Align.Center);
        }
        return h;
    }

    /// <summary>A row of plain chips (40 tall, white at 14 %, 16 semibold), wrapping; returns the height used.</summary>
    private static float WChips(Ctx ctx, IReadOnlyList<string> chips, float left, float top, float width, double t, double d)
    {
        const float h = 40, pad = 18, size = 16, gap = 10;
        if (chips.Count == 0) return 0;
        var y = top;
        float x = 0;
        using (ctx.Push(E(ctx, t, d)))
        {
            foreach (var chip in chips)
            {
                var w = Math.Min(width, ctx.Measure(ShareCardRenderer.SanitizeForRender(chip), size, 600) + pad * 2 + 1);
                if (x > 0 && x + w > width) { x = 0; y += h + gap; }
                var r = SKRect.Create(ctx.X.RightToLeft ? left + width - x - w : left + x, y, w, h);
                ctx.FillRound(r, h / 2, new SKColor(255, 255, 255, 36));
                ctx.Text(chip, r.Left + pad, y + (h - size * 1.21f) / 2, w - pad * 2, size, 600, SKColors.White, Align.Center);
                x += w + gap;
            }
        }
        return y + h - top;
    }

    /// <summary>
    /// A picture cut into five strips that slide in from alternating sides (from 350 ms after the
    /// swap, 80 ms apart, 1 s each) and close into the picture inside its rounded box.
    /// </summary>
    private static void WStrips(Ctx ctx, double t, string? path, SKRect box, string? initialOf, float fy)
    {
        float sum = 0;
        var shifts = new float[5];
        for (var k = 0; k < 5; k++)
        {
            var p = Out(ctx, t, WipeSwapMs + 350 + k * 80, 1000);
            sum += p;
            shifts[k] = (1 - p) * 1.04f * box.Width * (k % 2 == 0 ? -1 : 1);
        }
        if (ctx.Reduced)
        {
            using (ctx.Push(In(ctx, t, WipeSwapMs + 350, 800)))
            {
                ctx.Shadow(box, 22, 22, 60, 115);
                ctx.Picture(path, box, 22, false, initialOf, 1, 0.5f, fy);
            }
            return;
        }
        using (ctx.Push(sum / 5, 0, 0))
            ctx.Shadow(box, 22, 22, 60, 115);
        for (var k = 0; k < 5; k++)
        {
            var top = box.Top + k * 0.2f * box.Height;
            var bottom = Math.Min(box.Bottom, box.Top + (k * 0.2f + 0.203f) * box.Height);
            var dx = shifts[k];
            var left = Math.Max(box.Left, box.Left + dx);
            var right = Math.Min(box.Right, box.Right + dx);
            if (right - left < 0.5f) continue;
            ctx.C.Save();
            ctx.C.ClipRect(new SKRect(left, top, right, bottom));
            // The box stays (its rounded corners), the picture inside it moves with the strip.
            var area = box;
            area.Offset(dx, 0);
            ctx.Picture(path, box, 22, false, initialOf, 1, 0.5f, fy, area);
            ctx.C.Restore();
        }
    }

    /// <summary>The path of the picture an artist is shown with: their portrait, else a cover.</summary>
    private static (string? Path, bool Portrait) ArtistPicture(Ctx ctx, RecapArtist a)
    {
        var portrait = a.ImagePath != null && ctx.A.Image(a.ImagePath) != null;
        return (portrait ? a.ImagePath : a.ArtworkPath, portrait);
    }

    // ── 1 Opening: rows of covers, the year rolling in ───────────────────

    private static void WOpening(Ctx ctx, double t)
    {
        var x = ctx.X;
        WOpeningRows(ctx, t);

        var year = x.PeriodShort;
        var rolls = year.Length > 0 && year.All(c => c is >= '0' and <= '9');
        var ySize = rolls ? ctx.FitSize(year, 700, 250, 96, IW) : ctx.FitSize(year, 700, 160, 56, IW);
        var lh = 0.944f; // the mockup's 236 line for 250 type
        var nSize = ctx.FitSize(x.Name, 700, 112, 48, IW);
        const float rSize = 19;
        var total = ySize * lh + 18 + nSize + 26 + rSize * 1.21f;
        var top = (StageHeight - total) / 2;
        if (rolls) WYearRoll(ctx, t, year, top, ySize, lh);
        else
            using (ctx.Push(E(ctx, t, 0)))
                ctx.Text(year, IL, top, IW, ySize, 700, SKColors.White, Align.Center, lh);
        var nTop = top + ySize * lh + 18;
        using (ctx.Push(E(ctx, t, 900)))
            ctx.Text(x.Name, IL, nTop, IW, nSize, 700, SKColors.White, Align.Center, 1f);
        using (ctx.Push(E(ctx, t, 1250)))
            ctx.Text(x.Range, IL, nTop + nSize + 26, IW, rSize, 500, Sub, Align.Center);
    }

    /// <summary>The year's digits, each rolling up through nine digits into its place, 110 ms apart.</summary>
    private static void WYearRoll(Ctx ctx, double t, string year, float top, float size, float lh)
    {
        var line = size * lh;
        var tight = -0.04f * size; // the mockup's letter-spacing
        var widths = year.Select(c => ctx.Measure(c.ToString(), size, 700)).ToArray();
        var total = widths.Sum() + tight * (year.Length - 1);
        var pen = (StageWidth - total) / 2;
        for (var i = 0; i < year.Length; i++)
        {
            var d = year[i] - '0';
            var p = ctx.Reduced ? 1 : Open.Ease(Clamp01((t - (WipeSwapMs + 300 + i * 110)) / 1500));
            var offset = (float)(9 * line * p);
            var window = SKRect.Create(pen, top, widths[i], line);
            ctx.C.Save();
            ctx.C.ClipRect(window);
            for (var j = 0; j < 10; j++)
            {
                var y = top + j * line - offset;
                if (y <= top - line || y >= top + line) continue;
                ctx.Text(((d + 1 + j) % 10).ToString(), pen, y, widths[i] + 1, size, 700, SKColors.White, Align.Left, lh, cut: false, log: false);
                ctx.Log(((d + 1 + j) % 10).ToString(), SKRect.Create(pen, y, widths[i], line), window);
            }
            ctx.C.Restore();
            pen += widths[i] + tight;
        }
        ctx.Log(year, SKRect.Create((StageWidth - total) / 2, top, total, line), SKRect.Create(IL, top, IW, line));
    }

    /// <summary>Three rows of the period's covers drifting against each other over the whole
    /// width, dimmed (each row one image made once at the screen's pixel size, copied 1 : 1).</summary>
    private static void WOpeningRows(Ctx ctx, double t)
    {
        if (ctx.A.Wall.Count == 0 || ctx.Alpha <= 0.002f) return;
        var m = ctx.C.TotalMatrix;
        if (m.SkewX != 0 || m.SkewY != 0 || m.ScaleX <= 0 || Math.Abs(m.ScaleX - m.ScaleY) > 0.001f) return;
        const float step = OpeningTile + OpeningGap;
        var rowsTop = (StageHeight - (3 * OpeningTile + 2 * OpeningGap)) / 2;
        var u = ctx.Reduced ? 0 : Math.Min(t, LongestSlideMs);
        var reach = (float)(DriftUnits * LongestSlideMs / DriftMs);
        for (var r = 0; r < 3; r++)
        {
            // Rows 1 and 3 drift left from 0, row 2 right from -1250 (driftL / driftR).
            float offset, offMin, offMax;
            if (r == 1) { offset = (float)(-DriftUnits + DriftUnits * u / DriftMs); offMin = (float)-DriftUnits; offMax = offMin + reach; }
            else { offset = (float)(-DriftUnits * u / DriftMs); offMin = -reach; offMax = 0; }
            var fromU = (int)(Math.Floor((ctx.Screen.Left - offMax) / 50) * 50);
            var toU = (int)(Math.Ceiling((ctx.Screen.Right - offMin) / 50) * 50);
            var image = ctx.Pictures.OpeningRow(r, m.ScaleX, fromU, toU);
            if (image == null) return;
            var at = m.MapPoint(fromU + offset, rowsTop + r * step);
            ctx.C.Save();
            ctx.C.SetMatrix(SKMatrix.Identity);
            ctx.Image(image, SKRect.Create((float)Math.Round(at.X), (float)Math.Round(at.Y), image.Width, image.Height));
            ctx.C.Restore();
        }
    }

    // ── 2 Minutes listened, plays by hour ────────────────────────────────

    private static void WMinutes(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        const float colW = (IW - 56) / 2;
        var final = x.Number(s.Stats.TotalMinutes);
        var size = ctx.FitSize(final, 700, 190, 72, colW);
        var chipsH = 40f;
        var leftH = 36 + 18 + size + 26 + chipsH;
        var top = IMid - leftH / 2;
        var lx = Mx(ctx, IL, colW);
        WPill(ctx, x.MinutesLabel, IL, top, t, 0);
        using (ctx.Push(E(ctx, t, 120)))
            ctx.Text(x.Number(CountUp(ctx, t, s.Stats.TotalMinutes)), lx, top + 54, colW, size, 700, SKColors.White, Align.Start, 1f);
        WChips(ctx, x.MinuteChips, lx, top + 54 + size + 26, colW, t, 520);

        // Plays by hour: 24 bars rising, the busiest white.
        var hours = s.Stats.PlaysByHour is { Length: 24 } h ? h : new int[24];
        var max = hours.Max();
        if (max <= 0) return;
        var rx = Mx(ctx, IL + colW + 56, colW);
        const float headH = 18 * 1.21f, chartH = 250, axisH = 13 * 1.21f;
        var rTop = IMid - (headH + 18 + chartH + 10 + axisH) / 2;
        using (ctx.Push(E(ctx, t, 300)))
        {
            var peakW = ctx.Measure(x.PeakTitle, 18, 500);
            ctx.Text(x.PlaysByHour, rx, rTop, colW - peakW - 16, 18, 700, SKColors.White);
            ctx.Text(x.PeakTitle, rx, rTop, colW, 18, 500, Sub, Align.End);
            const float gap = 7;
            var bw = (colW - 23 * gap) / 24;
            var baseY = rTop + headH + 18 + chartH;
            for (var i = 0; i < 24; i++)
            {
                var full = Math.Max(0.02f, hours[i] / (float)max) * chartH;
                var grown = full * Out(ctx, t, WipeSwapMs + 700 + i * 22, 1000);
                if (grown <= 0.1f) continue;
                var k = x.RightToLeft ? 23 - i : i;
                var bar = SKRect.Create(rx + k * (bw + gap), baseY - grown, bw, grown);
                ctx.FillRound(bar, Math.Min(5, Math.Min(bw, grown) / 2), i == s.PeakHour ? SKColors.White : new SKColor(255, 255, 255, 77));
                ctx.Log("[bar]", bar, bar);
            }
            // The axis under the bars: midnight, 6, noon, 18 under their bars, the last hour at the end.
            var ticks = x.HourTicks;
            for (var q = 0; q < ticks.Count; q++)
            {
                var hour = q < 4 ? q * 6 : 23;
                var k = x.RightToLeft ? 23 - hour : hour;
                var cx = rx + k * (bw + gap) + bw / 2;
                var tw = ctx.Measure(ticks[q], 13, 500);
                var left = Math.Clamp(cx - tw / 2, rx, rx + colW - tw);
                ctx.Text(ticks[q], left, baseY + 10, tw + 1, 13, 500, Sub, Align.Left);
            }
        }
    }

    // ── 3 Top artists: one band each ─────────────────────────────────────

    private static void WArtists(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        WPill(ctx, x.ArtistsTitle, IL, IT, t, 0);
        var n = Math.Min(5, s.Artists.Count);
        const float top0 = IT + 36 + 16, gap = 8;
        var bh = (IB - top0 - 4 * gap) / 5;
        for (var i = 0; i < n; i++)
            WBand(ctx, t, i, s.Artists[i], top0 + i * (bh + gap), bh);
    }

    private static void WBand(Ctx ctx, double t, int i, RecapArtist a, float y, float bh)
    {
        var x = ctx.X;
        var (path, portrait) = ArtistPicture(ctx, a);
        var color = ctx.A.BandColor(path);
        var sl = ctx.Screen.Left;
        var sr = ctx.Screen.Right;
        float dx = 0, o = 1;
        if (ctx.Reduced) o = In(ctx, t, WipeSwapMs + 300 + i * 90, 900).O;
        else dx = (1 - Out(ctx, t, WipeSwapMs + 300 + i * 90, 900)) * 1.02f * (sr - sl) * (i % 2 == 0 ? -1 : 1);
        if (Math.Abs(dx) >= sr - sl) return;
        using var _ = ctx.Push(o, dx, 0);
        var band = new SKRect(sl, y, sr, y + bh);
        ctx.FillRect(band, color);

        // The play count at the end: a large plain figure, a small "plays" beside it.
        var figure = x.Number(a.Plays);
        var word = i < x.PlaysWord.Count ? x.PlaysWord[i] : string.Empty;
        var figW = ctx.Measure(figure, 46, 700);
        var wordW = ctx.Measure(word, 17, 500);
        var blockW = figW + 9 + wordW;
        var nameRoom = IR - blockW - 40 - 224;
        var nameW = Math.Min(ctx.Measure(ShareCardRenderer.SanitizeForRender(a.Name), 40, 700), nameRoom);

        // The name running through the band in big faint type, a loop in about 30 s, alternating direction.
        const float runSize = 74, runGap = 70;
        var runText = ShareCardRenderer.SanitizeForRender(a.Name);
        var cw = ctx.Measure(runText, runSize, 700) + runGap;
        if (cw > runGap)
        {
            var phase = ctx.Reduced ? 0 : (float)(t / 30000 * 4 * cw % cw);
            var start = i % 2 == 0 ? -phase : phase - cw;
            var first = (float)Math.Floor((sl - start) / cw) - 1;
            var runTop = y + (bh - runSize * 1.21f) / 2;
            var m = ctx.C.TotalMatrix;
            var run = m.SkewX == 0 && m.SkewY == 0 && m.ScaleX > 0 ? ctx.Pictures.RunImage(runText, runSize, m.ScaleX) : null;
            // Only where the shades leave it to be seen (its pixels under them cost for nothing).
            var openL = 0.8f * (224 + nameW + 90);
            var openR = IR - blockW - 110 + 0.28f * (StageWidth - (IR - blockW - 110));
            var open = x.RightToLeft ? new SKRect(StageWidth - openR, band.Top, StageWidth - openL, band.Bottom) : new SKRect(openL, band.Top, openR, band.Bottom);
            ctx.C.Save();
            ctx.C.ClipRect(open);
            for (var k = first; start + k * cw < sr; k++)
            {
                if (start + (k + 1) * cw < open.Left || start + k * cw > open.Right) continue;
                if (run != null)
                    ctx.Image(run, SKRect.Create(start + k * cw - 1 / m.ScaleX, runTop, run.Width / m.ScaleX, run.Height / m.ScaleX));
                else
                    ctx.Text(runText, start + k * cw, runTop, cw, runSize, 700, new SKColor(255, 255, 255, 51), Align.Left, log: false, cut: false);
            }
            ctx.C.Restore();
        }

        // The band's colour over the running name behind the rank, picture and name, and behind the figure.
        var whoRight = 224 + nameW + 90;
        BandShade(ctx, band, color, 0, whoRight, 0.8f, true);
        var nLeft = IR - blockW - 110;
        BandShade(ctx, band, color, nLeft, StageWidth, 0.72f, false);

        var mid = y + bh / 2;
        ctx.Text((i + 1).ToString(x.Culture), Mx(ctx, IL, 44), mid - 56 * 1.21f / 2, 44, 56, 700, SKColors.White);
        var pic = SKRect.Create(Mx(ctx, 128, 76), mid - 38, 76, 76);
        ctx.Shadow(pic, 38, 8, 22, 89);
        ctx.Picture(path, pic, 38, true, a.Name, 1, 0.5f, portrait ? 0.3f : 0.5f);
        ctx.Text(a.Name, Mx(ctx, 224, nameRoom), mid - 40 * 1.21f / 2, nameRoom, 40, 700, SKColors.White);
        var bx = Mx(ctx, IR - blockW, blockW);
        var rtl = x.RightToLeft;
        ctx.Text(figure, rtl ? bx + wordW + 9 : bx, mid - 46 * 1.21f / 2, figW + 1, 46, 700, SKColors.White, Align.Left);
        ctx.Text(word, rtl ? bx : bx + figW + 9, mid - 17 * 1.21f / 2 + 6, wordW + 1, 17, 500, new SKColor(255, 255, 255, 184), Align.Left);
    }

    /// <summary>The band's colour over a stretch of it (the mockup's .who / .n gradients): solid to
    /// <paramref name="solid"/> of the way from the band's own edge, then clear.</summary>
    private static void BandShade(Ctx ctx, SKRect band, SKColor color, float left, float right, float solid, bool fromStart)
    {
        // In stage units; mirrored in a right-to-left language. The solid part reaches the screen's edge.
        var rtl = ctx.X.RightToLeft;
        var a = rtl ? StageWidth - right : left;
        var b = rtl ? StageWidth - left : right;
        var solidAtStart = fromStart != rtl;
        var edgeL = solidAtStart ? ctx.Screen.Left : a;
        var edgeR = solidAtStart ? b : ctx.Screen.Right;
        // The solid part a plain fill, the gradient only where it fades (a gradient costs per pixel).
        var clear = color.WithAlpha(0);
        if (solidAtStart)
        {
            var edge = a + solid * (b - a);
            ctx.FillRect(new SKRect(edgeL, band.Top, edge, band.Bottom), color);
            ctx.HGradient(new SKRect(edge, band.Top, b, band.Bottom), edge, b, new[] { color, clear }, new[] { 0f, 1f });
        }
        else
        {
            var edge = a + (1 - solid) * (b - a);
            ctx.HGradient(new SKRect(a, band.Top, edge, band.Bottom), a, edge, new[] { clear, color }, new[] { 0f, 1f });
            ctx.FillRect(new SKRect(edge, band.Top, edgeR, band.Bottom), color);
        }
    }

    // ── 4 Top artist ─────────────────────────────────────────────────────

    private static void WTopArtist(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        if (s.Artists.Count == 0) return;
        var a = s.Artists[0];
        var (path, portrait) = ArtistPicture(ctx, a);
        const float ps = 480;
        var box = SKRect.Create(Mx(ctx, IL, ps), IMid - ps / 2, ps, ps);
        WStrips(ctx, t, path, box, a.Name, portrait ? 0.3f : 0.5f);

        const float cx0 = IL + ps + 64, colW = IR - cx0;
        var cx = Mx(ctx, cx0, colW);
        var (size, lines) = Headline(ctx, a.Name, colW, 84, 2);
        var nameH = lines.Count * size * 1.06f;
        var months = s.TopArtistByMonth;
        var fixedH = 36 + 16 + nameH + 10 + 24 * 1.21f;
        const float rowH = 17 * 1.21f + 7;
        var monthsH = months.Count > 0 ? 22 + 15 * 1.21f + 10 : 0;
        var rows = months.Count > 0 ? (int)Math.Min(months.Count, Math.Floor((IB - IT - fixedH - monthsH) / rowH)) : 0;
        var total = fixedH + (rows > 0 ? monthsH + rows * rowH - 7 : 0);
        var y = IMid - total / 2;
        WPill(ctx, x.TopArtistLabel, cx0, y, t, 0);
        y += 36 + 16;
        using (ctx.Push(E(ctx, t, 120)))
            for (var i = 0; i < lines.Count; i++)
                ctx.Text(lines[i], cx, y + i * size * 1.06f, colW, size, 700, SKColors.White, Align.Start, 1.06f);
        y += nameH + 10;
        using (ctx.Push(E(ctx, t, 260)))
            ctx.Text(x.TopArtistFact, cx, y, colW, 24, 600, SKColors.White);
        y += 24 * 1.21f;
        if (rows <= 0) return;
        y += 22;
        using (ctx.Push(E(ctx, t, 420)))
            ctx.Text(x.TopArtistByMonthLabel, cx, y, colW, 15, 500, Sub);
        y += 15 * 1.21f + 10;
        // The most recent months when they do not all fit (all time).
        var skip = months.Count - rows;
        var monthW = Enumerable.Range(skip, rows).Max(i => ctx.Measure(x.MonthNames[i], 17, 500));
        for (var r = 0; r < rows; r++)
        {
            var i = skip + r;
            using (ctx.Push(E(ctx, t, 500 + r * 60)))
            {
                var ry = y + r * rowH;
                ctx.Text(x.MonthNames[i], Mx(ctx, cx0, monthW + 1), ry, monthW + 1, 17, 500, new SKColor(255, 255, 255, 153));
                ctx.Text(months[i].Artist, Mx(ctx, cx0 + monthW + 20, colW - monthW - 20), ry, colW - monthW - 20, 17, 700, SKColors.White);
            }
        }
    }

    /// <summary>A big name: one line from <paramref name="max"/> down to 52, else up to
    /// <paramref name="maxLines"/> lines of 52, the last cut.</summary>
    private static (float Size, List<string> Lines) Headline(Ctx ctx, string text, float width, float max, int maxLines)
    {
        var size = ctx.FitSize(text, 700, max, 52, width);
        var lines = ctx.Lines(text, size, 700, width, maxLines);
        return (size, lines);
    }

    // ── 5 Top songs ──────────────────────────────────────────────────────

    private static void WSongs(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        if (s.Songs.Count == 0) return;
        WPill(ctx, x.SongsTitle, IL, IT, t, 0);
        var n = Math.Min(5, s.Songs.Count);
        const float rowH = 96, gap = 6, areaTop = IT + 36 + 16;
        var top = areaTop + (IB - areaTop - (n * rowH + (n - 1) * gap)) / 2;
        for (var i = 0; i < n; i++)
        {
            var so = s.Songs[i];
            var y = top + i * (rowH + gap);
            using (ctx.Push(E(ctx, t, 120 + i * 110)))
            {
                var mid = y + rowH / 2;
                ctx.Text((i + 1).ToString(x.Culture), Mx(ctx, IL, 56), mid - 34 * 1.21f / 2, 56, 34, 700, new SKColor(255, 255, 255, 128));
                ctx.Picture(so.ArtworkPath, SKRect.Create(Mx(ctx, IL + 78, 84), mid - 42, 84, 84), 12, false, so.Title);
                var plays = x.PlaysText(so.Plays);
                var playsW = ctx.Measure(plays, 22, 600);
                ctx.Text(plays, Mx(ctx, IR - playsW - 1, playsW + 1), mid - 22 * 1.21f / 2, playsW + 1, 22, 600, SKColors.White, Align.End);
                const float tx = IL + 78 + 84 + 22;
                var tw = IR - playsW - 22 - tx;
                var blockTop = mid - (56 + 8 + 17 * 1.21f) / 2;
                ctx.Text(so.Title, Mx(ctx, tx, tw), blockTop, tw, 56, 700, i == 0 ? SKColors.White : new SKColor(255, 255, 255, 158), Align.Start, 1f);
                ctx.Text(so.Artist, Mx(ctx, tx, tw), blockTop + 56 + 8, tw, 17, 500, new SKColor(255, 255, 255, 153));
            }
        }
    }

    // ── 6 Top album ──────────────────────────────────────────────────────

    private static void WAlbum(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        if (s.Album is not { } al) return;
        const float ps = 480;
        var box = SKRect.Create(Mx(ctx, IL, ps), IMid - ps / 2, ps, ps);
        WStrips(ctx, t, al.ArtworkPath, box, al.Name, 0.5f);

        const float cx0 = IL + ps + 64, colW = IR - cx0;
        var cx = Mx(ctx, cx0, colW);
        var (size, lines) = Headline(ctx, al.Name, colW, 84, 3);
        var nameH = lines.Count * size * 1.06f;
        var best = x.AlbumBest.Length > 0;
        var total = 36 + 16 + nameH + 10 + 24 * 1.21f + 22 + 40 + (best ? 22 + 19 * 1.21f : 0);
        var y = IMid - total / 2;
        WPill(ctx, x.TopAlbumLabel, cx0, y, t, 0);
        y += 36 + 16;
        using (ctx.Push(E(ctx, t, 120)))
            for (var i = 0; i < lines.Count; i++)
                ctx.Text(lines[i], cx, y + i * size * 1.06f, colW, size, 700, SKColors.White, Align.Start, 1.06f);
        y += nameH + 10;
        using (ctx.Push(E(ctx, t, 240)))
            ctx.Text(al.Artist, cx, y, colW, 24, 500, Sub);
        y += 24 * 1.21f + 22;
        y += WChips(ctx, x.AlbumChips, cx, y, colW, t, 380);
        if (!best) return;
        y += 22;
        using (ctx.Push(E(ctx, t, 520)))
        {
            // "Most played:" quiet, the song's title bold and white.
            var (lead, title) = x.AlbumBestParts;
            if (lead.Length == 0 || x.RightToLeft) ctx.Text(x.AlbumBest, cx, y, colW, 19, 600, SKColors.White);
            else
            {
                var lw = ctx.Measure(lead, 19, 500);
                ctx.Text(lead, cx, y, lw + 1, 19, 500, Sub, Align.Left, cut: false);
                ctx.Text(title, cx + lw, y, colW - lw, 19, 700, SKColors.White, Align.Left);
            }
        }
    }

    // ── 7 Top genres: a bar as wide as its share ─────────────────────────

    private static void WGenres(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        WPill(ctx, x.GenresTitle, IL, IT, t, 0);
        var n = Math.Min(5, s.Genres.Count);
        if (n == 0) return;
        var max = Math.Max(1e-9, s.Genres.Take(n).Max(g => g.Share));
        const float rowH = 84, gap = 10;
        var top = IT + 36 + 26;
        for (var i = 0; i < n; i++)
        {
            var g = s.Genres[i];
            var row = SKRect.Create(IL, top + i * (rowH + gap), IW, rowH);
            var share = Math.Max(0.14f, (float)(g.Share / max) * 0.92f);
            ShareBar(ctx, t, row, share, ctx.A.BandColor(g.ArtworkPath), g.Name, x.GenreShares[i], 100 + i * 90, i * 90, 30);
        }
    }

    /// <summary>A row: a faint track, the coloured fill growing to <paramref name="share"/> of it,
    /// the name inside at the start, the percent at the end.</summary>
    private static void ShareBar(Ctx ctx, double t, SKRect row, float share, SKColor color, string name, string percent, double d, double growD, float nameSize)
    {
        using (ctx.Push(E(ctx, t, d)))
        {
            ctx.FillRound(row, 16, new SKColor(255, 255, 255, 26));
            var w = row.Width * share * Out(ctx, t, WipeSwapMs + 600 + growD, 1200);
            if (w > 0.5f)
            {
                var fill = ctx.X.RightToLeft ? SKRect.Create(row.Right - w, row.Top, w, row.Height) : SKRect.Create(row.Left, row.Top, w, row.Height);
                ctx.FillRound(fill, Math.Min(16, w / 2), color);
                ctx.Log("[bar]", fill, fill);
            }
            var pw = ctx.Measure(percent, 26, 600);
            ctx.Text(percent, Mx(ctx, row.Right - 26 - pw - 1, pw + 1), row.Top + (row.Height - 26 * 1.21f) / 2, pw + 1, 26, 600, SKColors.White, Align.End);
            var nw = row.Width - 26 - 26 - pw - 24;
            ctx.Text(name, Mx(ctx, row.Left + 26, nw), row.Top + (row.Height - nameSize * 1.21f) / 2, nw, nameSize, 700, SKColors.White);
        }
    }

    // ── 8 Milestones: rings that close ───────────────────────────────────

    /// <summary>A milestone ring's size and stroke (stage units).</summary>
    internal const float RingSize = 268, RingStroke = 12;

    /// <summary>Where milestone ring <paramref name="i"/> of <paramref name="n"/> sits on the stage.</summary>
    internal static SKRect RingRect(int i, int n)
    {
        const float gap = 56;
        var total = n * RingSize + (n - 1) * gap;
        var cy = IT + 36 + (IB - IT - 36 - 60) / 2;
        return SKRect.Create(StageWidth / 2 - total / 2 + i * (RingSize + gap), cy - RingSize / 2, RingSize, RingSize);
    }

    private static void WMilestones(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        WPill(ctx, x.MilestonesTitle, IL, IT, t, 0);
        var n = Math.Min(3, s.Milestones.Count);
        for (var i = 0; i < n; i++)
        {
            var k = x.RightToLeft ? n - 1 - i : i;
            var r = RingRect(k, n);
            using (ctx.Push(E(ctx, t, 150 + i * 140)))
            {
                var radius = (RingSize - RingStroke) / 2 - 1;
                ctx.Ring(new SKPoint(r.MidX, r.MidY), radius, RingStroke, new SKColor(255, 255, 255, 36), 360);
                var sweep = 360 * Out(ctx, t, WipeSwapMs + 600 + i * 140, 1500);
                if (sweep > 0.1f) ctx.Ring(new SKPoint(r.MidX, r.MidY), radius, RingStroke, SKColors.White, sweep);
                if (ctx.Logging) ctx.Log($"[ring {Math.Round(sweep)}]", r, r);
                var figure = x.Number(s.Milestones[i].Threshold);
                var inner = r.Width - 2 * 40;
                var size = ctx.FitSize(figure, 700, 62, 32, inner);
                var labelLines = ctx.Lines(x.MilestoneLabels[i], 18, 500, inner, 2);
                var h = size + 8 + labelLines.Count * 18 * 1.21f;
                var y = r.MidY - h / 2;
                ctx.Text(figure, r.Left + 40, y, inner, size, 700, SKColors.White, Align.Center, 1f);
                for (var l = 0; l < labelLines.Count; l++)
                    ctx.Text(labelLines[l], r.Left + 40, y + size + 8 + l * 18 * 1.21f, inner, 18, 500, Sub, Align.Center);
            }
        }
    }

    // ── 9 Sound quality ──────────────────────────────────────────────────

    private static void WQuality(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        var st = s.Stats;
        const float colW = (IW - 56) / 2;
        var lx = Mx(ctx, IL, colW);
        var final = x.LosslessFinal;
        var size = ctx.FitSize(final, 700, 190, 72, colW);
        var leftH = 36 + 18 + size + 26 + 26 * 1.21f;
        var top = IMid - leftH / 2;
        WPill(ctx, x.QualityTitle, IL, top, t, 0);
        var counted = CountUp(ctx, t, st.LosslessPercent);
        using (ctx.Push(E(ctx, t, 120)))
            ctx.Text(ctx.Reduced || counted >= st.LosslessPercent - 1e-9 ? final : x.Percent(counted), lx, top + 54, colW, size, 700, SKColors.White, Align.Start, 1f);
        using (ctx.Push(E(ctx, t, 420)))
            ctx.Text(x.LosslessLine, lx, top + 54 + size + 26, colW, 26, 600, SKColors.White);

        var n = Math.Min(4, s.Formats.Count);
        if (n == 0) return;
        const float rowH = 84, gap = 10;
        var rTop = IMid - (n * rowH + (n - 1) * gap) / 2;
        var rx = IL + colW + 56;
        look.Wash.ToHsl(out var hue, out var sat, out _);
        int lossless = 0, lossy = 0;
        for (var i = 0; i < n; i++)
        {
            var f = s.Formats[i];
            // Lossless formats in the slide's own colour (the first strongest), the rest in greys.
            var color = f.Lossless
                ? SKColor.FromHsl(hue, Math.Clamp(sat, 40, 70), Math.Max(30, 46 - 8 * lossless++))
                : new SKColor((byte)(0x5B - 0x11 * Math.Min(2, lossy)), (byte)(0x5B - 0x11 * Math.Min(2, lossy)), (byte)(0x60 - 0x12 * Math.Min(2, lossy++)));
            var row = SKRect.Create(rx, rTop + i * (rowH + gap), colW, rowH);
            if (x.RightToLeft) row = SKRect.Create(Mx(ctx, rx, colW), row.Top, colW, rowH);
            ShareBar(ctx, t, row, Math.Max(0.16f, (float)(f.Percent / 100)), color, x.Formats[i].Name, x.Formats[i].Share, 200 + i * 90, i * 90, 30);
        }
    }

    // ── 10 Summary ───────────────────────────────────────────────────────

    private static void WEnd(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        const float cw = 1000, ch = 470;
        var card = SKRect.Create((StageWidth - cw) / 2, IMid - ch / 2, cw, ch);
        var rtl = x.RightToLeft;
        using (ctx.Push(E(ctx, t, 0)))
        {
            ctx.Shadow(card, 30, 30, 80, 128, exact: true);
            ctx.FillRound(card, 30, new SKColor(10, 10, 11, 153));
            var photo = SKRect.Create(rtl ? card.Right - ch : card.Left, card.Top, ch, ch);
            ctx.C.Save();
            ctx.C.ClipRect(photo);
            ctx.Picture(s.Album?.ArtworkPath ?? s.Slides[^1].ArtworkPath, card, 30, false, x.Name, 1, 0.5f, 0.5f, photo);
            ctx.C.Restore();

            var tx = rtl ? card.Left + 48 : photo.Right + 48;
            const float tw = cw - ch - 96;
            var y = card.Top + 44;
            var pillW = Math.Min(ctx.Measure(ShareCardRenderer.SanitizeForRender(x.Label), 15, 700) + 35, tw);
            var pill = SKRect.Create(rtl ? tx + tw - pillW : tx, y, pillW, 36);
            ctx.FillRound(pill, 18, SKColors.White);
            ctx.Text(x.Label, pill.Left + 17, y + (36 - 15 * 1.21f) / 2, pillW - 34, 15, 700, Ink, Align.Center);
            y += 36 + 14;
            var size = ctx.FitSize(x.Number(s.Stats.TotalMinutes), 700, 64, 36, tw);
            ctx.Text(x.Number(s.Stats.TotalMinutes), tx, y, tw, size, 700, SKColors.White, Align.Start, 1f);
            y += size + 4;
            ctx.Text(x.MinutesUnit, tx, y, tw, 19, 500, Sub);
            y += 19 * 1.21f;
            void Line(string label, string? value, string? picture, bool round)
            {
                if (string.IsNullOrEmpty(value)) return;
                y += 16;
                var pic = SKRect.Create(rtl ? tx + tw - 52 : tx, y, 52, 52);
                ctx.Picture(picture, pic, 9, round, value);
                var lx = rtl ? tx : tx + 66;
                ctx.Text(label, lx, y + 4, tw - 66, 13.5f, 500, Sub);
                ctx.Text(value, lx, y + 4 + 13.5f * 1.21f + 2, tw - 66, 19, 700, SKColors.White);
                y += 52;
            }
            if (s.Artists.Count > 0)
            {
                var (path, portrait) = ArtistPicture(ctx, s.Artists[0]);
                Line(x.TopArtistLabel, s.Artists[0].Name, path, portrait);
            }
            Line(x.TopAlbumLabel, s.Album?.Name, s.Album?.ArtworkPath, false);
            if (s.Songs.Count > 0) Line(x.TopSongLabel, s.Songs[0].Title, s.Songs[0].ArtworkPath, false);
        }
    }

    // ── Too little listening ─────────────────────────────────────────────

    private static void WNotEnough(Ctx ctx, RecapLook look)
    {
        var x = ctx.X;
        var lines = ctx.Lines(x.NotEnoughTitle, 56, 700, 900, 2);
        var total = 22 * 1.21f + 18 + lines.Count * 56 * 1.12f + 22 + 22 * 1.21f;
        var y = (IT + IB) / 2 - total / 2;
        ctx.Text(x.Name, IL, y, IW, 22, 600, look.Accent, Align.Center);
        y += 22 * 1.21f + 18;
        for (var i = 0; i < lines.Count; i++)
            ctx.Text(lines[i], IL, y + i * 56 * 1.12f, IW, 56, 700, SKColors.White, Align.Center, 1.12f);
        y += lines.Count * 56 * 1.12f + 22;
        ctx.Text(x.PeriodShort, IL, y, IW, 22, 500, Sub, Align.Center);
    }
}
