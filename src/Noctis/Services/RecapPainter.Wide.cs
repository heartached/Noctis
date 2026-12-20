using SkiaSharp;

namespace Noctis.Services;

// The wide layout (12-20b, the full-screen "Wrapped"): a landscape area gets backdrops edge to
// edge and every slide composed on a 1280 x 720 stage fitted and centred in it. No chrome and no
// label here: the window's own controls sit in the corners, so the stage's top 76 and bottom 88
// units stay empty. Same motion as the story: the backdrop cross-fades, the old content leaves
// sideways, the new comes in staggered.
public static partial class RecapPainter
{
    /// <summary>Width / height from which <see cref="Draw"/> uses the wide layout.</summary>
    public const float WideAspect = 1.2f;
    public const float StageWidth = 1280f, StageHeight = 720f;
    /// <summary>Stage bands kept free for the window's controls (top: progress, name, close;
    /// bottom: the song playing, the play buttons).</summary>
    public const float StageTopBand = 76f, StageBottomBand = 88f;

    private const float WL = 96, WW = 1088, WR = WL + WW;
    /// <summary>Middle of the free band between the controls.</summary>
    private const float WMid = (StageTopBand + StageHeight - StageBottomBand) / 2;
    /// <summary>How far the old content moves out and the new comes in from (stage units).</summary>
    private const float WideShift = 64;

    /// <summary>Where the stage sits in a <paramref name="width"/> x <paramref name="height"/> area (canvas pixels).</summary>
    public static SKRect StageRect(float width, float height)
    {
        var scale = Math.Min(width / StageWidth, height / StageHeight);
        var left = (width - StageWidth * scale) / 2;
        var top = (height - StageHeight * scale) / 2;
        return new SKRect(left, top, left + StageWidth * scale, top + StageHeight * scale);
    }

    private static void DrawWide(SKCanvas canvas, RecapAssets assets, RecapFrame frame, float width, float height,
        bool reduced, List<RecapTextBox>? textLog)
    {
        var story = assets.Story;
        var slide = Math.Clamp(frame.Slide, 0, story.Slides.Count - 1);
        using var ctx = new Ctx(canvas, assets, reduced, textLog) { LogPictures = true };
        canvas.Save();
        var screen = new SKRect(0, 0, width, height);
        ctx.FillRect(screen, new SKColor(0x11, 0x11, 0x11));

        var t = Math.Max(0, frame.T);
        var from = frame.From >= 0 && frame.From < story.Slides.Count && frame.From != slide ? frame.From : -1;
        var inChange = from >= 0 && t < TransitionMs(reduced);
        var dir = frame.Direction < 0 ? -1 : 1;

        if (inChange) WideBackdrop(ctx, from, frame.FromT + t, 1, screen, slide, from);
        var bgIn = reduced ? Clamp01(t / ReducedFadeMs) : Soft.Ease(Clamp01(t / BackgroundFadeMs));
        WideBackdrop(ctx, slide, t, (float)bgIn, screen, slide, inChange ? from : -1);

        var stage = StageRect(width, height);
        canvas.Translate(stage.Left, stage.Top);
        canvas.Scale(stage.Width / StageWidth);

        if (inChange && t < (reduced ? ReducedFadeMs : ExitMs))
        {
            var p = reduced ? t / ReducedFadeMs : Close.Ease(t / ExitMs);
            using (ctx.Push((float)(1 - p), reduced ? 0 : (float)(-WideShift * dir * p), 0))
                DrawWideSlide(ctx, from, frame.FromT + t);
        }
        if (from >= 0)
        {
            double o, x = 0;
            if (reduced) o = Clamp01(t / ReducedFadeMs);
            else
            {
                var p = Soft.Ease(Clamp01((t - EnterDelayMs) / EnterMs));
                o = p;
                x = WideShift * dir * (1 - p);
            }
            using (ctx.Push((float)o, (float)x, 0))
                DrawWideSlide(ctx, slide, t);
        }
        else
        {
            DrawWideSlide(ctx, slide, t);
        }
        canvas.Restore();
    }

    /// <summary>
    /// A slide's backdrop over the whole screen: its blurred cover plate (the opening: the wall of
    /// the year's covers), made once at the screen's own pixel size and copied 1 : 1, panning
    /// slowly sideways in whole pixels over the slide (a blur shows no steps). No blur and no
    /// stretch per frame: a stretched plate cost about 30 ms of a 2560 x 1440 raster frame.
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
            ? ctx.A.ScreenBackdrop(slide, dw, dh, current + 1, keep)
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
            case RecapSlideKind.Minutes: WMinutes(ctx, t, look); break;
            case RecapSlideKind.When: WWhen(ctx, t, look); break;
            case RecapSlideKind.Genres: WGenres(ctx, t, look); break;
            case RecapSlideKind.Artists: WArtists(ctx, t); break;
            case RecapSlideKind.TopArtist: WTopArtist(ctx, t, look); break;
            case RecapSlideKind.Songs: WSongs(ctx, t, look); break;
            case RecapSlideKind.Album: WAlbum(ctx, t, look, s.Duration.TotalMilliseconds); break;
            case RecapSlideKind.Discoveries: WDiscoveries(ctx, t); break;
            case RecapSlideKind.Quality: WQuality(ctx, t, look); break;
            case RecapSlideKind.Compare: WCompare(ctx, t, look); break;
            case RecapSlideKind.End: WEnd(ctx, t, look); break;
            default: WNotEnough(ctx, look); break;
        }
    }

    /// <summary>A box mirrored on the stage in a right-to-left language.</summary>
    private static float Mx(Ctx ctx, float left, float width) => ctx.X.RightToLeft ? StageWidth - left - width : left;

    /// <summary>The slide's one label, big, words rising in.</summary>
    private static void WTitle(Ctx ctx, double t, string title, double t0 = 150)
    {
        var size = ctx.FitSize(title, 700, 56, 34, WW);
        ctx.Words(title, WL, 92, WW, size, 700, SKColors.White, t, t0, 800, 24);
    }

    /// <summary>Cover art with a soft shadow, sized for the stage.</summary>
    private static void WArt(Ctx ctx, string? path, SKRect r, float radius, string? initialOf, bool round = false, float zoom = 1, float fy = 0.5f)
    {
        ctx.Shadow(r, round ? r.Width / 2 : radius, 24, 64, 115);
        ctx.Picture(path, r, radius, round, initialOf, zoom, 0.5f, fy);
    }

    // ── Opening: the hero ────────────────────────────────────────────────

    private static void WOpening(Ctx ctx, double t)
    {
        var x = ctx.X;
        var year = x.PeriodShort;
        var ySize = ctx.FitSize(year, 700, 232, 72, WW);
        var nSize = ctx.FitSize(x.Name, 700, 84, 36, WW);
        const float rSize = 20;
        var total = ySize + 8 + nSize * 1.1f + 30 + rSize * 1.21f;
        var top = WMid - total / 2;
        ctx.Words(year, WL, top, WW, ySize, 700, SKColors.White, t, 350, 1200, 48, Align.Center, 1f);
        var nTop = top + ySize + 8;
        ctx.Words(x.Name, WL, nTop, WW, nSize, 700, new SKColor(255, 255, 255, 225), t, 650, 1100, 32, Align.Center, 1.1f);
        using (ctx.Push(In(ctx, t, 1150, 900, 0, 0, 12)))
            ctx.Text(x.Range, WL, nTop + nSize * 1.1f + 30, WW, rSize, 500, Sub, Align.Center);
    }

    // ── Time listened ────────────────────────────────────────────────────

    private static void WMinutes(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        var first = s.FirstSong;
        var colW = first != null ? 660f : WW;
        var final = x.Number(s.Stats.TotalMinutes);
        var size = ctx.FitSize(final, 700, 184, 72, colW);
        var chipsH = 44f;
        var total = 24 * 1.21f + 14 + size + 34 + chipsH;
        var top = WMid - total / 2;
        var lx = Mx(ctx, WL, colW);
        using (ctx.Push(In(ctx, t, 250, 800, 0, 0, 14)))
            ctx.Text(x.MinutesLabel, lx, top, colW, 24, 600, look.Accent);
        var shown = x.Number(Count(ctx, t, s.Stats.TotalMinutes, 450, 1900));
        using (ctx.Push(In(ctx, t, 350, 900, 0, 0, 24)))
            ctx.Text(shown, lx, top + 24 * 1.21f + 14, colW, size, 700, SKColors.White, Align.Start, 1f);
        ctx.Chips(x.MinuteChips, lx, top + 24 * 1.21f + 14 + size + 34, colW, chipsH, 18, 17, t, 1500, 150);

        if (first == null) return;
        const float cs = 320;
        var cover = SKRect.Create(Mx(ctx, WR - cs, cs), 112, cs, cs);
        using (ctx.Push(In(ctx, t, 150, 1100, 0, 0, 0, 0.92f), new SKPoint(cover.MidX, cover.MidY)))
            WArt(ctx, first.ArtworkPath, cover, 22, first.Title);
        using (ctx.Push(In(ctx, t, 700, 900, 0, 0, 16)))
        {
            var y = cover.Bottom + 22;
            ctx.Text(x.FirstSongLabel, cover.Left, y, cs, 16, 600, look.Accent);
            ctx.Text(first.Title, cover.Left, y + 26, cs, 26, 700, SKColors.White);
            ctx.Text(first.Artist, cover.Left, y + 26 + 36, cs, 18, 500, Sub);
            ctx.Text(x.FirstSongWhen, cover.Left, y + 26 + 36 + 28, cs, 16, 500, Sub);
        }
    }

    // ── When you listen ──────────────────────────────────────────────────

    private static void WWhen(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        var st = s.Stats;
        WTitle(ctx, t, x.PeakTitle);

        var card = SKRect.Create(Mx(ctx, WL, 700), 184, 700, 300);
        using (ctx.Push(In(ctx, t, 400, 900, 0, 0, 20)))
        {
            ctx.Frost(card, 24);
            ctx.Text(x.PlaysByHour, card.Left + 24, card.Top + 20, 400, 16, 600, Sub);
            var hours = st.PlaysByHour is { Length: 24 } h ? h : new int[24];
            var max = Math.Max(1, hours.Max());
            var slot = (card.Width - 48) / 24;
            for (var i = 0; i < 24; i++)
            {
                var full = 10 + hours[i] / (float)max * 186;
                var grown = full * Grow(ctx, t, 650 + i * 25, 800);
                if (grown <= 0.1f) continue;
                var k = x.RightToLeft ? 23 - i : i;
                var bar = SKRect.Create(card.Left + 24 + k * slot + (slot - 16) / 2, card.Top + 252 - grown, 16, grown);
                ctx.FillRound(bar, 8, i == s.PeakHour ? look.Accent : new SKColor(255, 255, 255, 115));
            }
            for (var q = 0; q < 4; q++)
            {
                var k = x.RightToLeft ? 23 - q * 6 : q * 6;
                ctx.Text(x.HourTicks[q], card.Left + 24 + k * slot, card.Top + 262, 120, 14, 500, Sub, Align.Left);
            }
        }

        // Two plain facts under the chart.
        var b1 = Mx(ctx, WL, 330);
        using (ctx.Push(In(ctx, t, 1500, 800, 0, 0, 14)))
        {
            ctx.Text(x.BusiestDayLabel, b1, 510, 330, 16, 600, look.Accent);
            ctx.Text(x.BusiestDay, b1, 534, 330, 28, 700, SKColors.White);
            ctx.Text(x.BusiestMinutes + "  ·  " + x.BusiestPlays, b1, 572, 330, 16, 500, Sub);
        }
        var b2 = Mx(ctx, WL + 370, 330);
        using (ctx.Push(In(ctx, t, 1650, 800, 0, 0, 14)))
        {
            ctx.Text(x.StreakLabel, b2, 510, 330, 16, 600, look.Accent);
            ctx.Text(x.StreakDays, b2, 534, 330, 28, 700, SKColors.White);
            ctx.Text(x.StreakRange, b2, 572, 330, 16, 500, Sub);
        }

        if (s.PeakHourSong is { } song)
        {
            const float cs = 300;
            var cover = SKRect.Create(Mx(ctx, WR - cs, cs), 184, cs, cs);
            using (ctx.Push(In(ctx, t, 900, 1000, 0, 0, 0, 0.92f), new SKPoint(cover.MidX, cover.MidY)))
                WArt(ctx, song.ArtworkPath, cover, 22, song.Title);
            using (ctx.Push(In(ctx, t, 1200, 800, 0, 0, 12)))
            {
                ctx.Text(song.Title, cover.Left, cover.Bottom + 22, cs, 24, 700, SKColors.White);
                ctx.Text(song.Artist, cover.Left, cover.Bottom + 56, cs, 18, 500, Sub);
            }
        }
    }

    // ── Top genres ───────────────────────────────────────────────────────

    private static void WGenres(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        WTitle(ctx, t, x.GenresTitle);
        var n = Math.Min(5, s.Genres.Count);
        var max = n > 0 ? Math.Max(1e-9, s.Genres.Max(g => g.Share)) : 1;
        const float rowW = 700, rowH = 72, gap = 12;
        var top = 184 + (5 - n) * (rowH + gap) / 2;
        for (var i = 0; i < n; i++)
        {
            var g = s.Genres[i];
            var row = SKRect.Create(Mx(ctx, WL, rowW), top + i * (rowH + gap), rowW, rowH);
            using (ctx.Push(In(ctx, t, 350 + i * 120, 900, 0, 40 * (x.RightToLeft ? -1 : 1))))
            {
                ctx.Frost(row, 20);
                var fill = row.Width * (float)(g.Share / max) * Grow(ctx, t, 700 + i * 120, 1100);
                var bar = x.RightToLeft ? SKRect.Create(row.Right - fill, row.Top, fill, row.Height) : SKRect.Create(row.Left, row.Top, fill, row.Height);
                ctx.C.Save();
                ctx.C.ClipRect(bar);
                if (i == 0) ctx.FillRound(row, 20, look.Accent, 0.4f);
                else ctx.FillRound(row, 20, new SKColor(255, 255, 255, 36));
                ctx.C.Restore();
                float Rx(float left, float w) => x.RightToLeft ? row.Left + row.Right - left - w : left;
                ctx.Picture(g.ArtworkPath, SKRect.Create(Rx(row.Left + 10, 52), row.Top + 10, 52, 52), 12, false, g.Name);
                ctx.Text(g.Name, Rx(row.Left + 80, 470), row.Top + (rowH - 22 * 1.21f) / 2, 470, 22, 600, SKColors.White);
                ctx.Text(x.GenreShares[i], Rx(row.Right - 20 - 110, 110), row.Top + (rowH - 24 * 1.21f) / 2, 110, 24, 700, SKColors.White, Align.End);
            }
        }
        if (n > 0)
        {
            const float cs = 340;
            var cover = SKRect.Create(Mx(ctx, WR - cs, cs), 184 + (5 * (rowH + gap) - gap - cs) / 2, cs, cs);
            using (ctx.Push(In(ctx, t, 250, 1100, 0, 0, 0, 0.92f), new SKPoint(cover.MidX, cover.MidY)))
                WArt(ctx, s.Genres[0].ArtworkPath, cover, 24, s.Genres[0].Name);
        }
    }

    // ── Top artists, #2 to #5 ────────────────────────────────────────────

    private static void WArtists(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        WTitle(ctx, t, x.ArtistsTitle);
        var n = Math.Min(5, s.Artists.Count) - 1;
        if (n <= 0) return;
        const float tileW = 248, gap = 32, pic = 220;
        var total = n * tileW + (n - 1) * gap;
        var start = (StageWidth - total) / 2;
        for (var k = 0; k < n; k++)
        {
            var a = s.Artists[k + 1];
            var left = Mx(ctx, start + k * (tileW + gap), tileW);
            var r = SKRect.Create(left + (tileW - pic) / 2, 200, pic, pic);
            using (ctx.Push(In(ctx, t, 350 + k * 170, 1000, 0, 0, 30, 0.94f), new SKPoint(r.MidX, r.MidY)))
            {
                var portrait = a.ImagePath != null && ctx.A.Image(a.ImagePath) != null;
                ctx.Shadow(r, portrait ? pic / 2 : 28, 20, 52, 105);
                ctx.Picture(portrait ? a.ImagePath : a.ArtworkPath, r, 28, portrait, a.Name, 1, 0.5f, portrait ? 0.3f : 0.5f);
                var badge = SKRect.Create(x.RightToLeft ? r.Right - 46 : r.Left + 2, r.Top + 2, 44, 44);
                ctx.FillRound(badge, 22, new SKColor(0, 0, 0, 140));
                ctx.Text("#" + (k + 2).ToString(x.Culture), badge.Left, badge.Top + (44 - 17 * 1.21f) / 2, 44, 17, 700, SKColors.White, Align.Center);
                ctx.Text(a.Name, left, r.Bottom + 24, tileW, 26, 700, SKColors.White, Align.Center);
                ctx.Text(x.PlaysText(a.Plays), left, r.Bottom + 62, tileW, 18, 500, Sub, Align.Center);
            }
        }
    }

    // ── #1 artist ────────────────────────────────────────────────────────

    private static void WTopArtist(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        if (s.Artists.Count == 0) return;
        var a = s.Artists[0];
        var portrait = a.ImagePath != null && ctx.A.Image(a.ImagePath) != null;
        const float ps = 480;
        var photo = SKRect.Create(Mx(ctx, WL, ps), WMid - ps / 2, ps, ps);
        var fx = In(ctx, t, 0, 1600, 0, 0, 0, 0.94f);
        using (ctx.Push(fx, new SKPoint(photo.MidX, photo.MidY)))
            WArt(ctx, portrait ? a.ImagePath : a.ArtworkPath, photo, 32, a.Name, false, 1, portrait ? 0.3f : 0.5f);

        const float colW = 540;
        var cx = Mx(ctx, WR - colW, colW);
        var size = ctx.FitSize(a.Name, 700, 92, 56, colW);
        var lines = ctx.Lines(a.Name, size, 700, colW, 2);
        var nameH = lines.Count * size * 1.08f;
        var extra = x.TopArtistLines.Count;
        var total = 22 * 1.21f + 16 + nameH + 22 + 28 * 1.21f + (extra > 0 ? 18 + extra * 30 : 0);
        var y = WMid - total / 2;
        using (ctx.Push(In(ctx, t, 600, 800, 0, 0, 12)))
            ctx.Text(x.TopArtistLabel, cx, y, colW, 22, 600, look.Accent);
        y += 22 * 1.21f + 16;
        // The name is revealed by an edge moving across it; the letters stay still.
        var wipe = ctx.Reduced ? (float)Clamp01((t - 800) / 320) : (float)Soft.Ease(Clamp01((t - 800) / 1000));
        if (wipe > 0)
        {
            ctx.C.Save();
            var reveal = x.RightToLeft
                ? SKRect.Create(cx + colW * (1 - wipe) - 4, y - 8, colW * wipe + 8, nameH + 24)
                : SKRect.Create(cx - 4, y - 8, colW * wipe + 8, nameH + 24);
            ctx.C.ClipRect(reveal);
            for (var i = 0; i < lines.Count; i++)
                ctx.Text(lines[i], cx, y + i * size * 1.08f, colW, size, 700, SKColors.White, Align.Start, 1.08f);
            ctx.C.Restore();
        }
        y += nameH + 22;
        using (ctx.Push(In(ctx, t, 1300, 800, 0, 0, 12)))
        {
            var line = x.PlaysText(Count(ctx, t, a.Plays, 1300, 1500));
            if (x.TopArtistHours.Length > 0) line += "  ·  " + x.TopArtistHours;
            ctx.Text(line, cx, y, colW, 28, 600, SKColors.White);
        }
        y += 28 * 1.21f + 18;
        using (ctx.Push(In(ctx, t, 1800, 800, 0, 0, 10)))
            for (var i = 0; i < extra; i++)
                ctx.Text(x.TopArtistLines[i], cx, y + i * 30, colW, 19, 500, Sub);
    }

    // ── Top songs ────────────────────────────────────────────────────────

    private static void WSongs(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        if (s.Songs.Count == 0) return;
        var top = s.Songs[0];
        const float cs = 440;
        var cover = SKRect.Create(Mx(ctx, WL, cs), WMid - cs / 2, cs, cs);
        using (ctx.Push(In(ctx, t, 150, 1100, 0, 0, 0, 0.92f), new SKPoint(cover.MidX, cover.MidY)))
            WArt(ctx, top.ArtworkPath, cover, 26, top.Title);

        const float colW = 584;
        var cx = Mx(ctx, WR - colW, colW);
        var titleLines = ctx.Lines(top.Title, 40, 700, colW, 2);
        var rows = Math.Min(5, s.Songs.Count) - 1;
        var total = 22 * 1.21f + 12 + titleLines.Count * 46 + 8 + 20 * 1.21f + (rows > 0 ? 30 + rows * 68 - 12 : 0);
        var y = WMid - total / 2;
        using (ctx.Push(In(ctx, t, 450, 800, 0, 0, 12)))
            ctx.Text(x.SongsTitle, cx, y, colW, 22, 600, look.Accent);
        y += 22 * 1.21f + 12;
        using (ctx.Push(In(ctx, t, 550, 900, 0, 0, 16)))
            for (var i = 0; i < titleLines.Count; i++)
                ctx.Text(titleLines[i], cx, y + i * 46, colW, 40, 700, SKColors.White, Align.Start, 1.15f);
        y += titleLines.Count * 46 + 8;
        using (ctx.Push(In(ctx, t, 700, 800, 0, 0, 12)))
            ctx.Text(x.TopSongArtist + "  ·  " + x.PlaysText(Count(ctx, t, top.Plays, 700, 1200)), cx, y, colW, 20, 500, Sub);
        y += 20 * 1.21f + 30;
        for (var i = 1; i <= rows; i++)
        {
            var so = s.Songs[i];
            var ry = y + (i - 1) * 68;
            using (ctx.Push(In(ctx, t, 1050 + (i - 1) * 120, 800, 0, 30 * (x.RightToLeft ? -1 : 1))))
            {
                float Rx(float left, float w) => x.RightToLeft ? cx + cx + colW - left - w : left;
                ctx.Text((i + 1).ToString(x.Culture), Rx(cx, 34), ry + 14, 34, 22, 700, look.Accent);
                ctx.Picture(so.ArtworkPath, SKRect.Create(Rx(cx + 42, 56), ry, 56, 56), 12, false, so.Title);
                ctx.Text(so.Title, Rx(cx + 114, 360), ry + 3, 360, 20, 700, SKColors.White);
                ctx.Text(so.Artist, Rx(cx + 114, 360), ry + 31, 360, 16, 500, Sub);
                ctx.Text(x.Number(Count(ctx, t, so.Plays, 1250 + (i - 1) * 120, 800)), Rx(cx + colW - 100, 100), ry + 15, 100, 20, 700, SKColors.White, Align.End);
            }
        }
    }

    // ── Top album ────────────────────────────────────────────────────────

    private static void WAlbum(Ctx ctx, double t, RecapLook look, double duration)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        if (s.Album is not { } al) return;
        const float cs = 470;
        var art = SKRect.Create(Mx(ctx, WL + 20, cs), WMid - cs / 2, cs, cs);
        var zoom = ctx.Reduced ? 1.06f : 1f + 0.06f * (float)Clamp01(t / duration);
        using (ctx.Push(In(ctx, t, 150, 1100, 0, 0, 24, 0.95f), new SKPoint(art.MidX, art.MidY)))
            WArt(ctx, al.ArtworkPath, art, 26, al.Name, false, zoom);

        const float colW = 520;
        var cx = Mx(ctx, WR - colW, colW);
        var size = ctx.FitSize(al.Name, 700, 60, 40, colW);
        var lines = ctx.Lines(al.Name, size, 700, colW, 2);
        var chipsH = 40f;
        var total = 22 * 1.21f + 14 + lines.Count * size * 1.1f + 10 + 26 * 1.21f + 30 + chipsH + (x.AlbumBest.Length > 0 ? 24 + 19 * 1.21f : 0);
        var y = WMid - total / 2;
        using (ctx.Push(In(ctx, t, 600, 800, 0, 0, 12)))
            ctx.Text(x.TopAlbumLabel, cx, y, colW, 22, 600, look.Accent);
        y += 22 * 1.21f + 14;
        using (ctx.Push(In(ctx, t, 700, 900, 0, 0, 18)))
            for (var i = 0; i < lines.Count; i++)
                ctx.Text(lines[i], cx, y + i * size * 1.1f, colW, size, 700, SKColors.White, Align.Start, 1.1f);
        y += lines.Count * size * 1.1f + 10;
        using (ctx.Push(In(ctx, t, 850, 800, 0, 0, 12)))
            ctx.Text(al.Artist, cx, y, colW, 26, 500, Sub);
        y += 26 * 1.21f + 30;
        var used = ctx.Chips(x.AlbumChips, cx, y, colW, chipsH, 18, 17, t, 1200, 130);
        y += used + 24;
        using (ctx.Push(In(ctx, t, 1700, 800, 0, 0, 10)))
            ctx.Text(x.AlbumBest, cx, y, colW, 19, 500, Sub);
    }

    // ── New artists ──────────────────────────────────────────────────────

    private static void WDiscoveries(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        var n = s.NewArtists ?? 0;
        const float leftW = 500;
        var lx = Mx(ctx, WL, leftW);
        var size = ctx.FitSize(x.Number(n), 700, 260, 96, leftW);
        var total = size + 12 + 36 * 1.21f + (x.NewSongsLine.Length > 0 ? 12 + 22 * 1.21f : 0);
        var y = WMid - total / 2;
        using (ctx.Push(In(ctx, t, 200, 900, 0, 0, 24)))
            ctx.Text(x.Number(Count(ctx, t, n, 300, 1300)), lx, y, leftW, size, 700, SKColors.White, Align.Start, 1f);
        using (ctx.Push(In(ctx, t, 500, 800, 0, 0, 12)))
            ctx.Text(x.NewArtistsWord, lx, y + size + 12, leftW, 36, 700, SKColors.White);
        using (ctx.Push(In(ctx, t, 700, 800, 0, 0, 10)))
            ctx.Text(x.NewSongsLine, lx, y + size + 12 + 36 * 1.21f + 12, leftW, 22, 500, Sub);

        var count = Math.Min(3, s.NewArtistList.Count);
        const float cardW = 520, cardH = 136, gap = 16;
        var cTop = WMid - (count * (cardH + gap) - gap) / 2;
        var cx = Mx(ctx, WR - cardW, cardW);
        for (var i = 0; i < count; i++)
        {
            var a = s.NewArtistList[i];
            var card = SKRect.Create(cx, cTop + i * (cardH + gap), cardW, cardH);
            using (ctx.Push(In(ctx, t, 800 + i * 170, 900, 0, 50 * (x.RightToLeft ? -1 : 1))))
            {
                ctx.Frost(card, 24);
                var rtl = x.RightToLeft;
                var pic = SKRect.Create(rtl ? card.Right - 120 : card.Left + 16, card.Top + 16, 104, 104);
                var portrait = a.ImagePath != null && ctx.A.Image(a.ImagePath) != null;
                ctx.Shadow(pic, portrait ? 52 : 16, 8, 22, 80);
                ctx.Picture(portrait ? a.ImagePath : a.ArtworkPath, pic, 16, portrait, a.Name, 1, 0.5f, portrait ? 0.3f : 0.5f);
                var tx = rtl ? card.Left + 20 : card.Left + 140;
                ctx.Text(a.Name, tx, card.Top + 34, 360, 28, 700, SKColors.White);
                ctx.Text(i < x.NewArtistDates.Count ? x.NewArtistDates[i] : string.Empty, tx, card.Top + 76, 360, 18, 500, Sub);
            }
        }
    }

    // ── Sound quality ────────────────────────────────────────────────────

    private static void WQuality(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        var st = s.Stats;
        string Pct(double v, double final, string text) => ctx.Reduced || v >= final - 1e-9 ? text : x.Percent(v);
        var colW = s.HiRes != null ? 600f : WW;
        var lx = Mx(ctx, WL, colW);
        const float top = 124;
        using (ctx.Push(In(ctx, t, 200, 800, 0, 0, 12)))
            ctx.Text(x.LosslessLine, lx, top, colW, 22, 600, look.Accent);
        using (ctx.Push(In(ctx, t, 300, 900, 0, 0, 20)))
            ctx.Text(Pct(Count(ctx, t, st.LosslessPercent, 350, 1300), st.LosslessPercent, x.LosslessFinal), lx, top + 36, colW, 150, 700, SKColors.White, Align.Start, 1f);
        Track(ctx, SKRect.Create(lx, top + 204, colW, 14), st.LosslessPercent / 100, look.Accent, Grow(ctx, t, 600, 1300));
        using (ctx.Push(In(ctx, t, 900, 800, 0, 0, 12)))
            ctx.Text(x.HiResLine, lx, top + 252, colW, 22, 600, look.Accent);
        using (ctx.Push(In(ctx, t, 1000, 900, 0, 0, 16)))
            ctx.Text(Pct(Count(ctx, t, st.HiResPercent, 1050, 1100), st.HiResPercent, x.HiResFinal), lx, top + 286, colW, 72, 700, SKColors.White, Align.Start, 1f);
        Track(ctx, SKRect.Create(lx, top + 372, colW, 10), st.HiResPercent / 100, new SKColor(255, 255, 255, 191), Grow(ctx, t, 1200, 1300));
        ctx.Chips(x.Formats.Select(f => f.Name).ToList(), lx, top + 408, colW, 40, 16, 16, t, 1600, 120,
            dimTails: x.Formats.Select(f => f.Share).ToList());

        if (s.HiRes is { } hr)
        {
            const float cs = 360;
            var cover = SKRect.Create(Mx(ctx, WR - cs, cs), top + 10, cs, cs);
            using (ctx.Push(In(ctx, t, 1100, 1000, 0, 0, 0, 0.92f), new SKPoint(cover.MidX, cover.MidY)))
                WArt(ctx, hr.ArtworkPath, cover, 24, hr.Album);
            using (ctx.Push(In(ctx, t, 1500, 800, 0, 0, 12)))
            {
                ctx.Text(x.MostPlayedHiRes, cover.Left, cover.Bottom + 22, cs, 16, 600, look.Accent);
                ctx.Text(hr.Album, cover.Left, cover.Bottom + 48, cs, 24, 700, SKColors.White);
                ctx.Text(hr.Quality, cover.Left, cover.Bottom + 82, cs, 17, 500, Sub);
            }
        }
    }

    // ── Compared with before ─────────────────────────────────────────────

    private static void WCompare(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        var st = s.Stats;
        if (st.Previous is not { } prev) return;
        WTitle(ctx, t, x.CompareTitle);
        const float leftW = 460;
        var lx = Mx(ctx, WL, leftW);
        var delta = x.Delta;
        var shown = Count(ctx, t, Math.Abs(Math.Round(delta)), 500, 1200);
        var sign = Math.Round(delta) > 0 ? "+" : Math.Round(delta) < 0 ? "−" : string.Empty;
        var size = ctx.FitSize(sign + x.Percent(Math.Abs(Math.Round(delta))), 700, 150, 72, leftW);
        using (ctx.Push(In(ctx, t, 400, 900, 0, 0, 20)))
            ctx.Text(sign + x.Percent(shown), lx, 196, leftW, size, 700, look.Accent, Align.Start, 1f);

        var max = Math.Max(1, Math.Max(st.TotalMinutes, prev.Minutes));
        var rows = new[]
        {
            (x.CompareNow, x.CompareNowMinutes, st.TotalMinutes / (double)max, new SKColor(255, 255, 255, 235)),
            (x.ComparePrev, x.ComparePrevMinutes, prev.Minutes / (double)max, new SKColor(255, 255, 255, 115)),
        };
        for (var i = 0; i < 2; i++)
        {
            var y = 400 + i * 84;
            using (ctx.Push(In(ctx, t, 800 + i * 150, 800, 0, 0, 10)))
            {
                var right = ctx.Measure(rows[i].Item2, 20, 600);
                ctx.Text(rows[i].Item1, lx, y, leftW - right - 16, 20, 600, SKColors.White);
                ctx.Text(rows[i].Item2, lx, y, leftW, 20, 600, SKColors.White, Align.End);
            }
            Track(ctx, SKRect.Create(lx, y + 34, leftW, 16), rows[i].Item3, rows[i].Item4, Grow(ctx, t, 900 + i * 150, 1200));
        }

        const float cardW = 560;
        var card = SKRect.Create(Mx(ctx, WR - cardW, cardW), 184, cardW, 270);
        var buckets = st.Timeline;
        using (ctx.Push(In(ctx, t, 1100, 900, 0, 0, 16)))
        {
            ctx.Frost(card, 24);
            ctx.Text(x.MinutesOverTime, card.Left + 24, card.Top + 20, 400, 16, 600, Sub);
            if (buckets.Count > 0)
            {
                var mx = Math.Max(1, buckets.Max(b => b.Minutes));
                var slot = (card.Width - 48) / buckets.Count;
                var bw = Math.Min(24, slot * 0.62f);
                var step = Math.Min(35, 1200.0 / buckets.Count);
                for (var m = 0; m < buckets.Count; m++)
                {
                    var i = x.RightToLeft ? buckets.Count - 1 - m : m;
                    var full = 8 + buckets[m].Minutes / (float)mx * 160;
                    var h = full * Grow(ctx, t, 1300 + m * step, 800);
                    var bx = card.Left + 24 + i * slot + (slot - bw) / 2;
                    if (h > 0.1f)
                        ctx.FillRound(SKRect.Create(bx, card.Top + 222 - h, bw, h), Math.Min(7, bw / 2), m == s.BestBucket ? look.Accent : new SKColor(255, 255, 255, 102));
                    var label = m < x.TimelineLabels.Count ? x.TimelineLabels[m] : string.Empty;
                    if (label.Length > 0)
                        ctx.Text(label, bx + bw / 2 - slot / 2, card.Top + 230, slot, 13, 500, Sub, Align.Center);
                }
            }
        }
        if (x.BestLabel.Length > 0)
        {
            var row = SKRect.Create(card.Left, card.Bottom + 20, cardW, 100);
            using (ctx.Push(In(ctx, t, 2000, 800, 0, 0, 12)))
            {
                ctx.Frost(row, 22);
                var rtl = x.RightToLeft;
                ctx.Picture(s.BestBucketSong?.ArtworkPath, SKRect.Create(rtl ? row.Right - 86 : row.Left + 14, row.Top + 14, 72, 72), 14, false, s.BestBucketSong?.Title);
                var tx = rtl ? row.Left + 20 : row.Left + 104;
                ctx.Text(x.BestLabel, tx, row.Top + 22, 430, 16, 600, Sub);
                ctx.Text(x.BestLine, tx, row.Top + 48, 430, 21, 700, SKColors.White);
            }
        }
    }

    // ── End card ─────────────────────────────────────────────────────────

    private static void WEnd(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        const float cw = 1008, ch = 500;
        var card = SKRect.Create((StageWidth - cw) / 2, WMid - ch / 2, cw, ch);
        using (ctx.Push(In(ctx, t, 100, 1000, 0, 0, 30, 0.96f), new SKPoint(card.MidX, card.MidY)))
        {
            ctx.Shadow(card, 30, 28, 70, 120);
            ctx.FillRound(card, 30, look.Deep);
            var rtl = x.RightToLeft;
            var photo = SKRect.Create(rtl ? card.Right - ch : card.Left, card.Top, ch, ch);
            ctx.C.Save();
            ctx.C.ClipRect(photo);
            ctx.Picture(s.Album?.ArtworkPath ?? s.Slides[^1].ArtworkPath, card, 30, false, x.Name, 1, 0.5f, 0.5f, photo);
            ctx.C.Restore();
            var tx = rtl ? card.Left + 44 : photo.Right + 44;
            const float tw = cw - ch - 88;
            ctx.Text(x.Name, tx, card.Top + 44, tw, 18, 600, look.Accent);
            var ps = ctx.FitSize(x.PeriodShort, 700, 56, 32, tw);
            ctx.Text(x.PeriodShort, tx, card.Top + 72, tw, ps, 700, SKColors.White, Align.Start, 1.1f);
            ctx.Text(x.EndMinutes, tx, card.Top + 72 + ps * 1.1f + 6, tw, 20, 500, Sub);
            const float colW = (tw - 24) / 2;
            WColumn(ctx, rtl ? tx + colW + 24 : tx, card.Top + 200, colW, x.TopArtistsHeader, s.Artists.Select(a => a.Name).ToList());
            WColumn(ctx, rtl ? tx : tx + colW + 24, card.Top + 200, colW, x.TopSongsHeader, s.Songs.Select(a => a.Title).ToList());
            ctx.Text(x.EndFooter, tx, card.Bottom - 56, tw, 17, 500, Sub);
        }
    }

    private static void WColumn(Ctx ctx, float left, float top, float width, string header, IReadOnlyList<string> rows)
    {
        ctx.Text(header, left, top, width, 16, 600, Sub);
        for (var i = 0; i < Math.Min(5, rows.Count); i++)
            ctx.Text($"{(i + 1).ToString(ctx.X.Culture)}  {rows[i]}", left, top + 30 + i * 34, width, 19, 600, SKColors.White);
    }

    // ── Too little listening ─────────────────────────────────────────────

    private static void WNotEnough(Ctx ctx, RecapLook look)
    {
        var x = ctx.X;
        var lines = ctx.Lines(x.NotEnoughTitle, 56, 700, 900, 2);
        var total = 22 * 1.21f + 18 + lines.Count * 56 * 1.12f + 22 + 22 * 1.21f;
        var y = WMid - total / 2;
        ctx.Text(x.Name, WL, y, WW, 22, 600, look.Accent, Align.Center);
        y += 22 * 1.21f + 18;
        for (var i = 0; i < lines.Count; i++)
            ctx.Text(lines[i], WL, y + i * 56 * 1.12f, WW, 56, 700, SKColors.White, Align.Center, 1.12f);
        y += lines.Count * 56 * 1.12f + 22;
        ctx.Text(x.PeriodShort, WL, y, WW, 22, 500, Sub, Align.Center);
    }
}
