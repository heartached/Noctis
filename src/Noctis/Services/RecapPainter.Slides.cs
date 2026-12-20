using SkiaSharp;

namespace Noctis.Services;

// The slides of look B, laid out on the mockup's 405 x 720 story with its timings (story.js LB.*).
public static partial class RecapPainter
{
    private const float Pad = 28, ContentW = 349;
    /// <summary>The opening's wall shows down to here; below, its colour is solid (300 + 44 % of 420).</summary>
    private const float WallVisible = 300 + 0.44f * 420;

    /// <summary>The cover art box with its shadow (the mockup's .art: radius 18, 0 18 44 black 42 %).</summary>
    private static void Art(Ctx ctx, string? path, SKRect r, float radius, string? initialOf = null, bool round = false, float zoom = 1)
    {
        if (round) ctx.Shadow(r, r.Width / 2, 18, 44, 107);
        else ctx.Shadow(r, radius, 18, 44, 107);
        ctx.Picture(path, r, radius, round, initialOf, zoom);
    }

    /// <summary>A slide title with its words rising in, and the line under it (the mockup's hB).</summary>
    private static void Heading(Ctx ctx, double t, string title, string? sub, double t0 = 200)
    {
        var lines = ctx.Lines(title, 32, 700, ContentW, 2);
        for (var i = 0; i < lines.Count; i++)
            ctx.Words(lines[i], Pad, 76 + i * 32 * 1.12f, ContentW, 32, 700, SKColors.White, t, t0 + i * 120, 700, 14, Align.Start, 1.12f);
        if (string.IsNullOrEmpty(sub)) return;
        using (ctx.Push(In(ctx, t, t0 + 400, 700)))
            ctx.Text(sub, Pad, lines.Count > 1 ? 150 : 118, ContentW, 15, 500, Sub);
    }

    private static void Opening(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        var wall = ctx.A.Wall;
        // Three columns of covers drifting against each other over the 4 s. One shadow per column
        // (as strong as its covers are in): fifteen blurred shadows were most of a frame's cost.
        for (var c = 0; c < 3; c++)
        {
            var drift = ctx.Reduced ? 0 : (float)Clamp01(t / 4000) * (c == 1 ? 50 : -50);
            var colTop = (c == 1 ? -70 : -20) + drift;
            float shown = 0;
            for (var r = 0; r < 5; r++) shown += In(ctx, t, 150 + (c + r * 3) * 45, 900).O / 5;
            ctx.C.Save();
            ctx.C.ClipRect(SKRect.Create(0, 0, LogicalWidth, WallVisible));
            using (ctx.Push(shown, 0, 0))
                ctx.Shadow(SKRect.Create(Pad + c * 119, colTop, 111, 4 * 119 + 111), 14, 18, 44, 107);
            ctx.C.Restore();
            for (var r = 0; r < 5; r++)
            {
                var path = wall.Count > 0 ? wall[(c * 5 + r) % wall.Count] : null;
                var rect = SKRect.Create(Pad + c * 119, colTop + r * 119, 111, 111);
                if (rect.Top >= WallVisible) continue; // under the solid colour below
                var fx = In(ctx, t, 150 + (c + r * 3) * 45, 900, 0, 0, 0, 0.94f);
                using (ctx.Push(fx, new SKPoint(rect.MidX, rect.MidY)))
                    ctx.Picture(path, rect, 14, false, x.Name);
            }
        }
        ctx.Gradient(SKRect.Create(0, 0, LogicalWidth, 150), new[] { new SKColor(0, 0, 0, 158), new SKColor(0, 0, 0, 0) }, new[] { 0f, 1f });
        // Transparent to the slide's deep colour by 44 % of the way down, then solid (a solid fill
        // is far cheaper than a gradient over the same pixels).
        using (ctx.Push(In(ctx, t, 0, 600)))
        {
            ctx.Gradient(SKRect.Create(0, 300, LogicalWidth, WallVisible - 300 + 1), new[] { look.Deep.WithAlpha(0), look.Deep }, new[] { 0f, 1f });
            ctx.FillRect(SKRect.Create(0, WallVisible, LogicalWidth, LogicalHeight - WallVisible), look.Deep);
        }

        // The period big, the name under it, the dates small: nothing addressed to the listener.
        var top = ctx.FitSize(x.PeriodShort, 700, 64, 28, ContentW);
        ctx.Words(x.PeriodShort, Pad, 480, ContentW, top, 700, SKColors.White, t, 850, 800, 16);
        var bottom = ctx.FitSize(x.Name, 600, 42, 22, ContentW);
        ctx.Words(x.Name, Pad, 552, ContentW, bottom, 600, Sub, t, 1000, 800, 16);
        using (ctx.Push(In(ctx, t, 1400, 800)))
            ctx.Text(x.Range, Pad, 612, ContentW, 13.5f, 500, Sub);
    }

    private static void Minutes(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        var first = s.FirstSong;
        if (first != null)
        {
            var cover = SKRect.Create(Pad, 84, 196, 196);
            using (ctx.Push(In(ctx, t, 200, 1000, 0, 0, 0, 0.92f), new SKPoint(cover.MidX, cover.MidY)))
                Art(ctx, first.ArtworkPath, cover, 18, first.Title);
            using (ctx.Push(In(ctx, t, 600, 900, 0, 16)))
            {
                float y = 150;
                y += ctx.Block(x.FirstSongLabel, 240, y, 137, 12.5f, 500, Sub, 2, 1.35f);
                y += 6;
                ctx.Text(first.Title, 240, y, 137, 20, 700, SKColors.White);
                y += 20 * 1.21f + 2;
                ctx.Text(first.Artist, 240, y, 137, 14, 500, Sub);
                y += 14 * 1.21f + 8;
                ctx.Text(x.FirstSongWhen, 240, y, 137, 13, 500, Sub);
            }
        }
        using (ctx.Push(In(ctx, t, 900, 700)))
            ctx.Text(x.MinutesLabel, Pad, 318, ContentW, 17, 500, Sub);
        var minutes = Count(ctx, t, s.Stats.TotalMinutes, 1000, 1700);
        var number = x.Number(minutes);
        var size = ctx.FitSize(x.Number(s.Stats.TotalMinutes), 700, 78, 40, 360);
        using (ctx.Push(In(ctx, t, 950, 900, 0, 0, 14)))
            ctx.Text(number, 26, 342, 360, size, 700, SKColors.White);
        var chipsH = ctx.Chips(x.MinuteChips, Pad, 446, ContentW, 34, 14, 13.5f, t, 2000, 150);

        // Plays by hour (12-20: the former "When you listen" folded in), under the chips.
        var hours = s.Stats.PlaysByHour is { Length: 24 } h ? h : new int[24];
        if (hours.Max() <= 0) return;
        var card = SKRect.Create(Pad, Math.Min(446 + chipsH + 18, 676 - 140), ContentW, 140);
        using (ctx.Push(In(ctx, t, 1900, 800, 0, 0, 16)))
        {
            ctx.Frost(card, 18);
            var peakW = ctx.Measure(x.PeakTitle, 12.5f, 500);
            ctx.Text(x.PlaysByHour, card.Left + 16, card.Top + 14, card.Width - 48 - peakW, 12.5f, 600, Sub);
            ctx.Text(x.PeakTitle, card.Left + 16, card.Top + 14, card.Width - 32, 12.5f, 500, Sub, Align.End);
            var max = hours.Max();
            for (var i = 0; i < 24; i++)
            {
                var full = 4 + hours[i] / (float)max * 70;
                var grown = full * Grow(ctx, t, 2000 + i * 15, 800);
                if (grown <= 0.1f) continue;
                var k = x.RightToLeft ? 23 - i : i;
                var bar = SKRect.Create(card.Left + 16 + k * 13.2f, card.Top + 110 - grown, 9, grown);
                ctx.FillRound(bar, 4.5f, i == s.PeakHour ? SKColors.White : new SKColor(255, 255, 255, 115));
            }
            for (var q = 0; q < 4; q++)
            {
                var k = x.RightToLeft ? 23 - q * 6 : q * 6;
                ctx.Text(x.HourTicks[q], card.Left + 16 + k * 13.2f, card.Top + 116, 60, 10.5f, 500, Sub, Align.Left);
            }
        }
    }

    private static void Genres(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        Heading(ctx, t, x.GenresTitle, null);
        var max = s.Genres.Count > 0 ? Math.Max(1e-9, s.Genres.Max(g => g.Share)) : 1;
        for (var i = 0; i < Math.Min(5, s.Genres.Count); i++)
        {
            var g = s.Genres[i];
            var row = SKRect.Create(Pad, 166 + i * 80, ContentW, 68);
            using (ctx.Push(In(ctx, t, 400 + i * 110, 900, 0, 30)))
            {
                ctx.Frost(row, 18);
                // The fill: the row's rounded shape cut square where the share ends (a plain rect
                // clip; a rounded anti-aliased clip is costly on the CPU).
                var fill = row.Width * (float)(g.Share / max) * Grow(ctx, t, 800 + i * 110, 1100);
                var bar = ctx.X.RightToLeft ? SKRect.Create(row.Right - fill, row.Top, fill, row.Height) : SKRect.Create(row.Left, row.Top, fill, row.Height);
                ctx.C.Save();
                ctx.C.ClipRect(bar);
                if (i == 0) ctx.FillRound(row, 18, look.Accent, 0.38f);
                else ctx.FillRound(row, 18, new SKColor(255, 255, 255, 36));
                ctx.C.Restore();
                // Mirrored in a right-to-left language: the picture on the right, the share on the left.
                float Mx(float left, float w) => ctx.X.RightToLeft ? LogicalWidth - left - w : left;
                ctx.Picture(g.ArtworkPath, SKRect.Create(Mx(row.Left + 10, 48), row.Top + 10, 48, 48), 12, false, g.Name);
                var lines = ctx.Lines(g.Name, 15.5f, 600, 200, 2);
                var lh = 15.5f * 1.2f;
                var top = row.Top + (row.Height - lines.Count * lh) / 2;
                for (var l = 0; l < lines.Count; l++)
                    ctx.Text(lines[l], Mx(row.Left + 70, 200), top + l * lh, 200, 15.5f, 600, SKColors.White, Align.Start, 1.2f);
                ctx.Text(x.GenreShares[i], Mx(row.Right - 16 - 70, 70), row.Top + (row.Height - 18 * 1.21f) / 2, 70, 18, 700, SKColors.White, Align.End);
            }
        }
    }

    private static void Artists(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        Heading(ctx, t, x.ArtistsTitle, null);
        var count = Math.Min(5, s.Artists.Count);
        var k = 0;
        for (var ai = count - 1; ai >= 1; ai--, k++)
        {
            var a = s.Artists[ai];
            int col = (ai - 1) % 2, row = (ai - 1) / 2;
            if (x.RightToLeft) col = 1 - col;
            var tile = SKRect.Create(Pad + col * 181, 166 + row * 220, 168, 206);
            using (ctx.Push(In(ctx, t, 300 + k * 160, 900, 0, 0, 24, 0.94f), new SKPoint(tile.MidX, tile.MidY)))
            {
                ctx.Frost(tile, 22);
                var pic = SKRect.Create(tile.Left + 24, tile.Top + 16, 120, 120);
                var portrait = a.ImagePath != null && ctx.A.Image(a.ImagePath) != null;
                ctx.Shadow(pic, portrait ? 60 : 20, 10, 26, 89);
                ctx.Picture(portrait ? a.ImagePath : a.ArtworkPath, pic, 20, portrait, a.Name);
                var badge = SKRect.Create(tile.Left + 10, tile.Top + 10, 30, 30);
                ctx.FillRound(badge, 15, new SKColor(0, 0, 0, 115));
                ctx.Text("#" + (ai + 1), badge.Left, badge.Top + (30 - 12.5f * 1.21f) / 2, 30, 12.5f, 700, SKColors.White, Align.Center);
                ctx.Text(a.Name, tile.Left + 12, tile.Top + 148, 144, 16, 700, SKColors.White, Align.Center);
                ctx.Text(x.PlaysText(a.Plays), tile.Left + 12, tile.Top + 172, 144, 13, 500, Sub, Align.Center);
            }
        }
    }

    private static void TopArtist(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        if (s.Artists.Count == 0) return;
        var a = s.Artists[0];
        var photo = SKRect.Create(0, 0, LogicalWidth, 500);
        var path = a.ImagePath != null && ctx.A.Image(a.ImagePath) != null ? a.ImagePath : a.ArtworkPath;
        var fx = In(ctx, t, 0, 2600, 0, 0, 0, 1.14f);
        using (ctx.Push(fx.O, 0, 0))
            ctx.Picture(path, photo, 0, false, a.Name, fx.S, 0.5f, 0.25f);
        ctx.Gradient(SKRect.Create(0, 0, LogicalWidth, 120), new[] { new SKColor(0, 0, 0, 128), new SKColor(0, 0, 0, 0) }, new[] { 0f, 1f });
        ctx.Gradient(SKRect.Create(0, 250, LogicalWidth, 252), new[] { look.Deep.WithAlpha(0), look.Deep }, new[] { 0f, 1f });
        ctx.FillRect(SKRect.Create(0, 500, LogicalWidth, 220), look.Deep);

        using (ctx.Push(In(ctx, t, 900, 800)))
            ctx.Text(x.TopArtistLabel, Pad, 460, ContentW, 14, 600, look.Accent);
        // The name is revealed by a mask edge moving across it; the letters stay still.
        var size = ctx.FitSize(a.Name, 700, 50, 26, ContentW);
        var wipe = ctx.Reduced ? 1f : (float)Soft.Ease(Clamp01((t - 1100) / 900));
        if (ctx.Reduced) wipe = (float)Clamp01((t - 1100) / 320);
        if (wipe > 0)
        {
            ctx.C.Save();
            var reveal = x.RightToLeft
                ? SKRect.Create(Pad + ContentW * (1 - wipe), 470, ContentW * wipe + 4, size * 1.5f)
                : SKRect.Create(Pad - 4, 470, ContentW * wipe + 4, size * 1.5f);
            ctx.C.ClipRect(reveal);
            ctx.Text(a.Name, Pad, 482, ContentW, size, 700, SKColors.White);
            ctx.C.Restore();
        }
        using (ctx.Push(In(ctx, t, 1400, 800)))
        {
            var line = x.PlaysText(Count(ctx, t, a.Plays, 1500, 1500));
            if (x.TopArtistHours.Length > 0) line += ", " + x.TopArtistHours;
            ctx.Text(line, Pad, 552, ContentW, 18, 600, SKColors.White);
        }
        using (ctx.Push(In(ctx, t, 2000, 800)))
            for (var i = 0; i < x.TopArtistLines.Count; i++)
                ctx.Text(x.TopArtistLines[i], Pad, 586 + i * 21, ContentW, 14, 500, Sub, Align.Start, 1.5f);
    }

    private static void Songs(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        if (s.Songs.Count == 0) return;
        var top = s.Songs[0];
        var cover = SKRect.Create(97, 74, 210, 210);
        using (ctx.Push(In(ctx, t, 200, 1000, 0, 0, 0, 0.92f), new SKPoint(cover.MidX, cover.MidY)))
            Art(ctx, top.ArtworkPath, cover, 20, top.Title);
        using (ctx.Push(In(ctx, t, 600, 800, 0, 0, 10)))
            ctx.Text(top.Title, Pad, 296, ContentW, 24, 700, SKColors.White, Align.Center);
        using (ctx.Push(In(ctx, t, 750, 800)))
        {
            var line = x.TopSongArtist + "  ·  " + x.PlaysText(Count(ctx, t, top.Plays, 800, 1200));
            ctx.Text(line, Pad, 330, ContentW, 14, 500, Sub, Align.Center);
        }
        for (var i = 1; i < Math.Min(5, s.Songs.Count); i++)
        {
            var so = s.Songs[i];
            var y = 372 + (i - 1) * 58;
            using (ctx.Push(In(ctx, t, 1200 + (i - 1) * 110, 800, 0, 24)))
            {
                var rtl = x.RightToLeft;
                float Lx(float left, float w) => rtl ? LogicalWidth - left - w : left;
                ctx.Text((i + 1).ToString(x.Culture), Lx(28, 20), y + 15, 20, 14, 700, look.Accent, Align.Start);
                ctx.Picture(so.ArtworkPath, SKRect.Create(Lx(52, 44), y + 3, 44, 44), 10, false, so.Title);
                ctx.Text(so.Title, Lx(108, 200), y + 6, 200, 15, 700, SKColors.White);
                ctx.Text(so.Artist, Lx(108, 200), y + 27, 200, 12.5f, 500, Sub);
                ctx.Text(x.Number(Count(ctx, t, so.Plays, 1400 + (i - 1) * 110, 800)), Lx(LogicalWidth - 28 - 64, 64), y + 14, 64, 15, 700, SKColors.White, Align.End);
            }
        }
    }

    private static void Album(Ctx ctx, double t, RecapLook look, double duration)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        if (s.Album is not { } al) return;
        var art = SKRect.Create(57, 76, 291, 291);
        var zoom = ctx.Reduced ? 1.06f : 1f + 0.06f * (float)Clamp01(t / duration);
        using (ctx.Push(In(ctx, t, 200, 1000, 0, 0, 20, 0.96f), new SKPoint(art.MidX, art.MidY)))
            Art(ctx, al.ArtworkPath, art, 22, al.Name, zoom: zoom);
        using (ctx.Push(In(ctx, t, 800, 800)))
            ctx.Text(x.TopAlbumLabel, Pad, 388, ContentW, 13.5f, 600, look.Accent, Align.Center);
        using (ctx.Push(In(ctx, t, 900, 800, 0, 0, 10)))
            ctx.Text(al.Name, Pad, 410, ContentW, 28, 700, SKColors.White, Align.Center);
        using (ctx.Push(In(ctx, t, 1050, 800)))
            ctx.Text(al.Artist, Pad, 448, ContentW, 16, 500, Sub, Align.Center);
        ctx.Chips(x.AlbumChips, Pad, 492, ContentW, 32, 13, 13, t, 1400, 120, centred: true);
        using (ctx.Push(In(ctx, t, 1900, 800)))
            ctx.Text(x.AlbumBest, Pad, 542, ContentW, 13.5f, 500, Sub, Align.Center);
    }

    /// <summary>Milestones (12-20): up to three rings, one under another, each closing round its
    /// figure, in the portrait look.</summary>
    private static void Milestones(Ctx ctx, double t)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        Heading(ctx, t, x.MilestonesTitle, null);
        var n = Math.Min(3, s.Milestones.Count);
        const float d = 150, gap = 28;
        var top = 150 + (3 - n) * (d + gap) / 2;
        for (var i = 0; i < n; i++)
        {
            var r = SKRect.Create((LogicalWidth - d) / 2, top + i * (d + gap), d, d);
            using (ctx.Push(In(ctx, t, 400 + i * 150, 900, 0, 0, 16)))
            {
                ctx.Ring(new SKPoint(r.MidX, r.MidY), d / 2 - 5, 8, new SKColor(255, 255, 255, 36), 360);
                var sweep = 360 * Grow(ctx, t, 700 + i * 150, 1500);
                if (sweep > 0.1f) ctx.Ring(new SKPoint(r.MidX, r.MidY), d / 2 - 5, 8, SKColors.White, sweep);
                var figure = x.Number(s.Milestones[i].Threshold);
                var size = ctx.FitSize(figure, 700, 34, 18, d - 36);
                ctx.Text(figure, r.Left + 18, r.MidY - (size + 4 + 12 * 1.21f) / 2, d - 36, size, 700, SKColors.White, Align.Center, 1f);
                ctx.Text(x.MilestoneLabels[i], r.Left + 14, r.MidY - (size + 4 + 12 * 1.21f) / 2 + size + 4, d - 28, 12, 500, Sub, Align.Center);
            }
        }
    }

    private static void Quality(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        var st = s.Stats;
        string Pct(double v, double final, string text) => ctx.Reduced || v >= final - 1e-9 ? text : x.Percent(v);
        using (ctx.Push(In(ctx, t, 200, 900, 0, 0, 12)))
            ctx.Text(Pct(Count(ctx, t, st.LosslessPercent, 300, 1200), st.LosslessPercent, x.LosslessFinal), 24, 76, 360, 96, 700, SKColors.White);
        using (ctx.Push(In(ctx, t, 600, 800)))
            ctx.Text(x.LosslessLine, Pad, 190, ContentW, 18, 600, SKColors.White);
        Track(ctx, SKRect.Create(Pad, 228, ContentW, 12), st.LosslessPercent / 100, look.Accent, Grow(ctx, t, 700, 1300));
        using (ctx.Push(In(ctx, t, 1000, 800)))
            ctx.Text(Pct(Count(ctx, t, st.HiResPercent, 1100, 1000), st.HiResPercent, x.HiResFinal), 26, 270, 360, 44, 700, SKColors.White);
        using (ctx.Push(In(ctx, t, 1200, 800)))
            ctx.Text(x.HiResLine, Pad, 324, ContentW, 15, 500, Sub);
        Track(ctx, SKRect.Create(Pad, 354, ContentW, 12), st.HiResPercent / 100, new SKColor(255, 255, 255, 191), Grow(ctx, t, 1300, 1300));
        var chipsH = ctx.Chips(x.Formats.Select(f => f.Name).ToList(), Pad, 392, ContentW, 32, 13, 13, t, 1700, 120,
            dimTails: x.Formats.Select(f => f.Share).ToList());
        if (s.HiRes is { } hr)
        {
            // Under the format pills, however many rows they took.
            var row = SKRect.Create(Pad, Math.Max(452, 392 + chipsH + 20), ContentW, 80);
            using (ctx.Push(In(ctx, t, 2100, 800, 0, 0, 12)))
            {
                ctx.Frost(row, 20);
                var rtl = x.RightToLeft;
                ctx.Picture(hr.ArtworkPath, SKRect.Create(rtl ? row.Right - 68 : row.Left + 12, row.Top + 12, 56, 56), 12, false, hr.Album);
                var tx = rtl ? row.Left + 16 : row.Left + 82;
                ctx.Text(x.MostPlayedHiRes, tx, row.Top + 16, 250, 12.5f, 500, Sub);
                ctx.Text(x.HiResRow, tx, row.Top + 37, 250, 16, 700, SKColors.White);
            }
        }
    }

    /// <summary>A thin frosted track with a fill of <paramref name="share"/> (0-1) grown by <paramref name="grow"/>.</summary>
    private static void Track(Ctx ctx, SKRect r, double share, SKColor fill, float grow)
    {
        ctx.Frost(r, r.Height / 2);
        var w = r.Width * (float)Math.Clamp(share, 0, 1) * grow;
        if (w <= 0.5f) return;
        var bar = ctx.X.RightToLeft ? SKRect.Create(r.Right - w, r.Top, w, r.Height) : SKRect.Create(r.Left, r.Top, w, r.Height);
        ctx.FillRound(bar, r.Height / 2, fill);
    }

    /// <summary>Where the end card's four buttons sit (Save image, Save video, Copy, Replay), in story units.</summary>
    public static SKRect EndButtonRect(int i) => SKRect.Create(40 + i % 2 * (158 + 9), 556 + i / 2 * 48, 158, 42);

    private static void End(Ctx ctx, double t, RecapLook look)
    {
        var s = ctx.A.Story;
        var x = ctx.X;
        var card = SKRect.Create(40, 66, 325, 474);
        using (ctx.Push(In(ctx, t, 100, 900, 0, 0, 24, 0.96f), new SKPoint(card.MidX, card.MidY)))
        {
            ctx.Shadow(card, 26, 24, 60, 115);
            ctx.FillRound(card, 26, look.Deep);
            var photo = SKRect.Create(card.Left, card.Top, 325, 220);
            ctx.C.Save();
            ctx.C.ClipRect(photo);
            ctx.Picture(s.Album?.ArtworkPath ?? s.Slides[^1].ArtworkPath, card, 26, false, x.Name, 1, 0.5f, 0.4f, photo);
            ctx.C.Restore();
            ctx.Gradient(SKRect.Create(card.Left, card.Top + 120, 325, 102), new[] { look.Deep.WithAlpha(0), look.Deep }, new[] { 0f, 1f });
            var tx = card.Left + 20;
            ctx.Text(x.Name, tx, card.Top + 200, 285, 13, 600, look.Accent);
            ctx.Text(x.PeriodShort, tx, card.Top + 216, 285, 28, 700, SKColors.White);
            ctx.Text(x.EndMinutes, tx, card.Top + 252, 285, 14, 500, Sub);
            Column(ctx, x.RightToLeft ? card.Left + 170 : tx, card.Top + 292, x.TopArtistsHeader, s.Artists.Select(a => a.Name).ToList());
            Column(ctx, x.RightToLeft ? tx : card.Left + 170, card.Top + 292, x.TopSongsHeader, s.Songs.Select(a => a.Title).ToList());
            ctx.Text(x.EndFooter, tx, card.Top + 432, 285, 12.5f, 500, Sub);
        }
    }

    private static void Column(Ctx ctx, float left, float top, string header, IReadOnlyList<string> rows)
    {
        ctx.Text(header, left, top, 135, 12, 500, Sub);
        for (var i = 0; i < Math.Min(5, rows.Count); i++)
            ctx.Text($"{(i + 1).ToString(ctx.X.Culture)}  {rows[i]}", left, top + 12 * 1.21f + 5 + i * 21, 135, 13, 600, SKColors.White, Align.Start, 21f / 13f);
    }

    private static void NotEnough(Ctx ctx, RecapLook look)
    {
        var x = ctx.X;
        ctx.Text(x.Name, Pad, 250, ContentW, 15, 600, look.Accent, Align.Center);
        ctx.Block(x.NotEnoughTitle, Pad, 276, ContentW, 30, 700, SKColors.White, 3, 1.15f, Align.Center);
        ctx.Text(x.PeriodShort, Pad, 560, ContentW, 13.5f, 500, Sub, Align.Center);
    }
}
