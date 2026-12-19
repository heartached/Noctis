using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using static Noctis.Tests.MiniPlayerFullArtworkTests;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-08: "when you resize the full artwork mode and the lyrics mode of the miniplayer
/// the text and other ui elements (play next prev buttons etc) also scales proportionally bcz rn
/// they overlap". Walks Full Artwork and every lyrics mode (beside, below, from a design) over a
/// grid of window sizes, from each mode's floor to large, and checks the chrome from the
/// controls' laid-out bounds: no two visible controls / text lines intersect, and none leaves
/// the window or the column that clips it.
/// </summary>
[Collection("MetadataServiceStatics")]
public class MiniPlayerChromeScaleTests
{
    public enum Mode { FullArtwork, LyricsBeside, LyricsBelow, DesignLyrics, Classic }

    /// <summary>Each mode's sizes: its floor, small, tall-narrow, wide-short, the canonical size,
    /// and large. Lyrics beside only exists inside the classic limits (the size picks the form);
    /// Lyrics from a design keeps the lyrics at any classic size, down to 160x140.</summary>
    internal static readonly Dictionary<Mode, (double W, double H)[]> Grid = new()
    {
        [Mode.FullArtwork] = new[] { (240.0, 240.0), (260.0, 420.0), (420.0, 260.0), (300.0, 300.0), (400.0, 400.0), (600.0, 600.0), (420.0, 900.0), (900.0, 420.0), (1200.0, 900.0) },
        [Mode.LyricsBeside] = new[] { (540.0, 320.0), (540.0, 840.0), (960.0, 320.0), (640.0, 412.0), (760.0, 560.0), (960.0, 840.0) },
        [Mode.LyricsBelow] = new[] { (260.0, 380.0), (300.0, 520.0), (420.0, 740.0), (900.0, 380.0), (640.0, 1000.0), (1000.0, 1200.0) },
        [Mode.DesignLyrics] = new[] { (160.0, 140.0), (220.0, 200.0), (360.0, 140.0), (200.0, 420.0), (400.0, 300.0), (640.0, 412.0), (960.0, 840.0) },
        // The neighbours: the classic forms the size picks (icon, bar, card, tall card), the
        // tall card being what "Full Artwork" was before 12-05 (v1.7.4).
        [Mode.Classic] = new[] { (160.0, 140.0), (240.0, 150.0), (420.0, 188.0), (960.0, 200.0), (240.0, 240.0), (340.0, 432.0), (500.0, 330.0), (160.0, 260.0), (230.0, 320.0), (340.0, 520.0), (530.0, 840.0) },
    };

    internal static async Task<(MiniPlayerWindow Win, MiniPlayerViewModel Vm)> OpenIn(Mode mode, MiniPlayerViewModel vm)
    {
        var start = mode == Mode.LyricsBeside ? (640.0, 412.0) : (420.0, 188.0);
        var win = new MiniPlayerWindow { DataContext = vm, Width = start.Item1, Height = start.Item2 };
        win.Show();
        await PumpFor(300);
        switch (mode)
        {
            case Mode.FullArtwork:
                vm.ToggleFullArtworkCommand.Execute(null);
                await Landed(() => vm.IsFullArtworkActive && vm.Form == MiniPlayerForm.LargeIcon);
                break;
            case Mode.LyricsBeside:
                Assert.Equal(MiniPlayerForm.Lyrics, vm.Form);
                break;
            case Mode.LyricsBelow:
                vm.ToggleLyricsShapeCommand.Execute(null);
                await Landed(() => vm.IsLyricsBelow);
                break;
            case Mode.DesignLyrics:
                vm.SetDesignCommand.Execute("Pill");
                await Landed(() => vm.Form == MiniPlayerForm.Pill);
                vm.ToggleLyricsFormCommand.Execute(null);
                await Landed(() => vm.Form == MiniPlayerForm.Lyrics);
                break;
        }
        return (win, vm);
    }

    internal static async Task ResizeTo(MiniPlayerWindow win, double w, double h)
    {
        win.Width = w;
        win.Height = h;
        // The lyric font settles 120 ms after the size stops (debounced).
        await PumpFor(400);
    }

    /// <summary>The visible chrome the user reads or clicks: buttons, sliders, the title / artist
    /// marquees, the time labels, the volume glyph and the Lyrics-below thumb. Not descended
    /// into (a button's glyph is part of the button). The waveform sits under its slider by
    /// design and is skipped.</summary>
    internal static List<(string Name, Control C, Rect R)> Chrome(Window win, Control host)
    {
        var list = new List<(string, Control, Rect)>();
        void Walk(Visual v, string path)
        {
            foreach (var child in v.GetVisualChildren())
            {
                if (child is not Control c || !c.IsEffectivelyVisible) continue;
                string? kind = c switch
                {
                    Button b => "Button" + Tag(b),
                    Slider s => "Slider" + Tag(s),
                    MarqueeTextBlock m => "Text" + Tag(m),
                    TextBlock t when t.Classes.Contains("mini-time") || t.Classes.Contains("mini-no-track") => "Text" + Tag(t),
                    Viewbox vb when vb.Classes.Contains("mini-volume-max") => "Glyph.volume-max",
                    Border bd when bd.Name == "LyricsBelowThumb" => "Thumb",
                    _ => null,
                };
                if (c is WaveformSeekBar) continue;
                if (kind != null)
                {
                    if (c.Bounds.Width > 0 && c.Bounds.Height > 0 && c.TransformToVisual(win) is { } m)
                        list.Add((kind, c, new Rect(c.Bounds.Size).TransformToAABB(m)));
                    continue;
                }
                Walk(c, path);
            }
        }
        Walk(host, "");
        return list;
    }

    private static string Tag(Control c)
    {
        if (!string.IsNullOrEmpty(c.Name)) return "#" + c.Name;
        var cls = c.Classes.FirstOrDefault(x => x.StartsWith("mini-") && x is not ("mini-transport" or "mini-slider" or "mini-time"));
        return cls != null ? "." + cls : "";
    }

    internal static Rect Bounds(Window win, Control c) =>
        c.TransformToVisual(win) is { } m ? new Rect(c.Bounds.Size).TransformToAABB(m) : default;

    /// <summary>The chrome host of a mode and the region it must stay in.</summary>
    internal static (Control Host, Control Region) HostOf(MiniPlayerWindow win, Mode mode) => mode switch
    {
        Mode.Classic when ((MiniPlayerViewModel)win.DataContext!).Form is var f && f != MiniPlayerForm.LargeIcon && f != MiniPlayerForm.Lyrics =>
            f switch
            {
                MiniPlayerForm.Icon => (win.FindControl<Grid>("IconFormRoot")!, win.FindControl<Grid>("IconFormRoot")!),
                MiniPlayerForm.Bar => (win.FindControl<Grid>("BarFormRoot")!, win.FindControl<Grid>("BarFormRoot")!),
                _ => (win.FindControl<Grid>("CardFormRoot")!, win.FindControl<Grid>("CardFormRoot")!),
            },
        Mode.FullArtwork or Mode.Classic when ((MiniPlayerViewModel)win.DataContext!).Form == MiniPlayerForm.LargeIcon => (win.FindControl<Grid>("LargeControls")!, win.FindControl<Panel>("LargeIconFormRoot")!),
        _ => (win.FindControl<Grid>("LyricsArtControls")!, win.FindControl<Panel>("LyricsArtColumn")!),
    };

    /// <summary>Every defect at the current size, as plain lines (empty = clean).</summary>
    internal static List<string> Defects(MiniPlayerWindow win, Mode mode)
    {
        const double eps = 0.5;
        var defects = new List<string>();
        var (host, region) = HostOf(win, mode);
        var items = Chrome(win, host);
        var client = new Rect(win.ClientSize);
        var regionRect = Bounds(win, region).Intersect(client);
        if (items.Count == 0) defects.Add("no visible chrome");
        foreach (var (name, _, r) in items)
        {
            if (r.X < client.X - eps || r.Y < client.Y - eps || r.Right > client.Right + eps || r.Bottom > client.Bottom + eps)
                defects.Add($"{name} {Fmt(r)} leaves the window {Fmt(client)}");
            else if (r.X < regionRect.X - eps || r.Y < regionRect.Y - eps || r.Right > regionRect.Right + eps || r.Bottom > regionRect.Bottom + eps)
                defects.Add($"{name} {Fmt(r)} leaves its column {Fmt(regionRect)}");
        }
        for (var i = 0; i < items.Count; i++)
        for (var j = i + 1; j < items.Count; j++)
        {
            var a = items[i].R.Deflate(eps);
            var b = items[j].R.Deflate(eps);
            if (a.Intersects(b))
                defects.Add($"{items[i].Name} {Fmt(items[i].R)} overlaps {items[j].Name} {Fmt(items[j].R)}");
        }
        // Lyrics below: the lyrics row starts under the header.
        if (mode == Mode.LyricsBelow || (mode == Mode.DesignLyrics && win.FindControl<Grid>("LyricsFormRoot")!.Classes.Contains("lyrics-below")))
        {
            var pane = Bounds(win, win.FindControl<Panel>("LyricsPane")!);
            foreach (var (name, _, r) in items)
                if (r.Deflate(eps).Intersects(pane))
                    defects.Add($"{name} {Fmt(r)} overlaps the lyrics {Fmt(pane)}");
        }
        else if (mode is not (Mode.FullArtwork or Mode.Classic))
        {
            // Beside: the lyrics column keeps some room.
            var pane = Bounds(win, win.FindControl<Panel>("LyricsPane")!);
            if (pane.Width < 60) defects.Add($"lyrics column only {pane.Width:0} wide");
        }
        return defects;
    }

    private static string Describe(Visual? v) => v == null ? "nothing"
        : string.Join(" < ", v.GetSelfAndVisualAncestors().Take(4).Select(a => a.GetType().Name
            + (a is Control { Name: { Length: > 0 } n } ? "#" + n : "") + (a is StyledElement se && se.Classes.Count > 0 ? "." + string.Join(".", se.Classes) : "")));

    internal static string Fmt(Rect r) => $"[{r.X:0.#},{r.Y:0.#} {r.Width:0.#}x{r.Height:0.#}]";

    internal static MiniPlayerViewModel MakeSongViewModel()
    {
        var vm = MakeViewModel();
        vm.Player.Duration = TimeSpan.FromMinutes(3);
        vm.Player.CurrentTrack = new Track
        {
            Id = Guid.NewGuid(),
            Title = "An Extraordinarily Long Song Title That Never Seems To End (Extended Remix)",
            Artist = "The Very Long Named Artist Collective feat. Somebody Else Entirely",
            Album = "Album", FilePath = "song.mp3", Duration = TimeSpan.FromMinutes(3), IsExplicit = true,
        };
        return vm;
    }

    // ── 1. The failing test: the grid ─────────────────────────────

    [AvaloniaTheory]
    [InlineData(Mode.FullArtwork)]
    [InlineData(Mode.LyricsBeside)]
    [InlineData(Mode.LyricsBelow)]
    [InlineData(Mode.DesignLyrics)]
    [InlineData(Mode.Classic)]
    public async Task EverySize_KeepsTheChromeInsideTheWindow_WithNothingOverlapping(Mode mode)
    {
        var (win, vm) = await OpenIn(mode, MakeSongViewModel());
        var all = new List<string>();
        try
        {
            foreach (var (w, h) in Grid[mode])
            {
                await ResizeTo(win, w, h);
                foreach (var d in Defects(win, mode))
                    all.Add($"{mode} {w}x{h} (client {win.ClientSize.Width:0}x{win.ClientSize.Height:0}): {d}");
            }
        }
        finally
        {
            win.Close();
            vm.Dispose();
        }
        Assert.True(all.Count == 0, string.Join("\n", all));
    }

    // Lyrics opened from a design: the size no longer picks the form there, and at the classic
    // floor (160x140) the art column (190 wide at least) took the whole window, the lyrics went
    // to nothing and "…" / the time left fell off its edge. The split's own floor holds while
    // the lyrics show, and Hide Lyrics still glides back to the small design.
    [AvaloniaFact]
    public async Task LyricsFromADesign_KeepTheSplitsFloor_AndHideLyricsGoesBackToTheDesignsSize()
    {
        var (win, vm) = await OpenIn(Mode.DesignLyrics, MakeSongViewModel());
        try
        {
            Assert.Equal(MiniPlayerViewModel.LyricsSplitMinWidth, win.MinWidth);
            Assert.Equal(MiniPlayerViewModel.LyricsSplitMinHeight, win.MinHeight);
            Assert.Equal(960, win.MaxWidth);
            await ResizeTo(win, 160, 140);
            Assert.Equal(MiniPlayerViewModel.LyricsSplitMinWidth, win.ClientSize.Width, 1.0);
            Assert.Equal(MiniPlayerViewModel.LyricsSplitMinHeight, win.ClientSize.Height, 1.0);
            Assert.Equal(MiniPlayerForm.Lyrics, vm.Form);

            vm.ToggleLyricsFormCommand.Execute(null);
            var (pw, ph) = MiniPlayerViewModel.CanonicalSize(MiniPlayerForm.Pill);
            await Landed(() => vm.Form == MiniPlayerForm.Pill && SizeIs(win, pw, ph));
            Assert.True(SizeIs(win, pw, ph), $"expected {pw}x{ph}, was {win.Width}x{win.Height}");
            Assert.Equal(160, win.MinWidth);
            Assert.Equal(84, win.MinHeight);
        }
        finally
        {
            win.Close();
            vm.Dispose();
        }
    }

    // ── 3. Scale with the window (Settings ▸ "Scale Controls With Window Size") ──

    [Fact]
    public void ChromeScale_IsOneAtEachModesDefaultSize_FollowsTheTighterSide_WithinItsBounds()
    {
        static double S(MiniPlayerForm f, bool full, bool below, double w, double h, bool on = true) =>
            MiniPlayerViewModel.ChromeScale(f, full, below, w, h, on);

        // Each mode's own default size is today's size.
        Assert.Equal(1, S(MiniPlayerForm.LargeIcon, true, false, 400, 400));
        Assert.Equal(1, S(MiniPlayerForm.Lyrics, false, false, 640, 412));
        Assert.Equal(1, S(MiniPlayerForm.Lyrics, false, true, 420, 740));
        // Larger: the tighter side, in 0.05 steps, at most 1.6 (the lyric text's own cap).
        Assert.Equal(1.5, S(MiniPlayerForm.Lyrics, false, false, 960, 840));
        Assert.Equal(1.2, S(MiniPlayerForm.Lyrics, false, false, 760, 560));
        Assert.Equal(1.6, S(MiniPlayerForm.LargeIcon, true, false, 1200, 900));
        Assert.Equal(1.05, S(MiniPlayerForm.LargeIcon, true, false, 900, 420));
        Assert.Equal(1.6, S(MiniPlayerForm.Lyrics, false, true, 1000, 1200));
        // Smaller: down to 0.8 (the 30 px buttons stay 24 px).
        Assert.Equal(0.8, S(MiniPlayerForm.LargeIcon, true, false, 240, 240));
        Assert.Equal(0.8, S(MiniPlayerForm.Lyrics, false, true, 260, 380));
        // Off, or any other form (the tall card without Full Artwork included): 1.
        Assert.Equal(1, S(MiniPlayerForm.LargeIcon, true, false, 1200, 900, on: false));
        Assert.Equal(1, S(MiniPlayerForm.Lyrics, false, false, 960, 840, on: false));
        Assert.Equal(1, S(MiniPlayerForm.LargeIcon, false, false, 530, 840));
        Assert.Equal(1, S(MiniPlayerForm.Card, false, false, 340, 432));
        Assert.Equal(1, S(MiniPlayerForm.Bar, false, false, 960, 200));
        Assert.Equal(1, S(MiniPlayerForm.Pill, false, false, 360, 140));
        Assert.Equal(1, S(MiniPlayerForm.LargeIcon, true, false, double.NaN, 400));
    }

    /// <summary>Setting off (the default): no transform at any size, the cover column keeps its
    /// 190..320 bounds.</summary>
    [AvaloniaTheory]
    [InlineData(Mode.FullArtwork)]
    [InlineData(Mode.LyricsBeside)]
    [InlineData(Mode.LyricsBelow)]
    public async Task SettingOff_NothingScales_AtAnySize(Mode mode)
    {
        var (win, vm) = await OpenIn(mode, MakeSongViewModel());
        try
        {
            Assert.False(vm.Settings.MiniPlayerScaleControls);
            foreach (var (w, h) in Grid[mode])
            {
                await ResizeTo(win, w, h);
                Assert.Equal(1, win.ChromeScale);
                Assert.Null(win.FindControl<LayoutTransformControl>("LargeChromeScale")!.LayoutTransform);
                Assert.Null(win.FindControl<LayoutTransformControl>("LyricsChromeScale")!.LayoutTransform);
                if (mode == Mode.LyricsBeside)
                {
                    var column = win.FindControl<Grid>("LyricsFormRoot")!.ColumnDefinitions[0];
                    Assert.Equal(190, column.MinWidth);
                    Assert.Equal(320, column.MaxWidth);
                }
            }
        }
        finally
        {
            win.Close();
            vm.Dispose();
        }
    }

    /// <summary>Setting on: at every size of every mode the controls take the expected scale, stay
    /// inside the window with nothing overlapping, no button is under 24 px, a press at each
    /// button's scaled centre lands on that button, and the window's edges are still its resize
    /// grips (the controls never cover them).</summary>
    [AvaloniaTheory]
    [InlineData(Mode.FullArtwork)]
    [InlineData(Mode.LyricsBeside)]
    [InlineData(Mode.LyricsBelow)]
    [InlineData(Mode.DesignLyrics)]
    [InlineData(Mode.Classic)]
    public async Task SettingOn_ControlsScaleWithTheWindow_InsideIt_Unoverlapped_AndClickable(Mode mode)
    {
        var vm = MakeSongViewModel();
        vm.Settings.MiniPlayerScaleControls = true;
        var (win, _) = await OpenIn(mode, vm);
        var all = new List<string>();
        try
        {
            // Presses need real geometry: the headless stub's rounded-rect FillContains answers
            // false for points well inside RootPanel's clip (measured: [0,0 236x236] r=26.5 does
            // not contain (184,139)), so every press landed on the root border. Under
            // NOCTIS_TEST_SKIA=1 they are checked; the bounds checks run either way.
            var pressesCount = HeadlessTestApp.RealRendering;
            foreach (var (w, h) in Grid[mode])
            {
                await ResizeTo(win, w, h);
                var at = $"{mode} {w}x{h} (client {win.ClientSize.Width:0}x{win.ClientSize.Height:0})";
                var expected = MiniPlayerViewModel.ChromeScale(vm.Form, vm.IsFullArtworkActive, vm.IsLyricsBelow,
                    win.ClientSize.Width, win.ClientSize.Height, true);
                if (Math.Abs(win.ChromeScale - expected) > 0.001)
                    all.Add($"{at}: scale {win.ChromeScale}, expected {expected}");
                all.AddRange(Defects(win, mode).Select(d => $"{at}: {d}"));
                var (host, _) = HostOf(win, mode);
                foreach (var (name, c, r) in Chrome(win, host))
                {
                    if (c is not Button) continue;
                    if (r.Width < 24 - 0.01 || r.Height < 24 - 0.01)
                        all.Add($"{at}: {name} {Fmt(r)} is under 24 px");
                    // The play button is 38 at scale 1.
                    if (c.Classes.Contains("mini-play") && Math.Abs(r.Width - 38 * expected) > 0.6)
                        all.Add($"{at}: {name} is {r.Width:0.#} wide, expected {38 * expected:0.#}");
                    // Next at the end of the queue is disabled, which takes no press.
                    if (!c.IsEffectivelyEnabled) continue;
                    var hit = win.InputHitTest(r.Center) as Visual;
                    if (pressesCount && (hit == null || (hit != c && !c.IsVisualAncestorOf(hit))))
                        all.Add($"{at}: a press at {name}'s centre lands on {Describe(hit)}");
                }
                foreach (var edge in new[]
                         {
                             // The grips are 6 wide inside the card's 1.5 px outline.
                             new Point(4, win.ClientSize.Height / 2), new Point(win.ClientSize.Width - 4, win.ClientSize.Height / 2),
                             new Point(win.ClientSize.Width / 2, 4), new Point(win.ClientSize.Width / 2, win.ClientSize.Height - 4),
                         })
                {
                    var hit = win.InputHitTest(edge) as Visual;
                    if (pressesCount && hit?.GetSelfAndVisualAncestors().OfType<Border>().Any(b => b.Classes.Contains("resize-grip")) != true)
                        all.Add($"{at}: the edge at {edge} is {Describe(hit)}, not a resize grip");
                }
            }
        }
        finally
        {
            win.Close();
            vm.Dispose();
        }
        Assert.True(all.Count == 0, string.Join("\n", all));
    }

    /// <summary>The "…" menu opens against the scaled button: its card's right edge lines up with
    /// the button's right edge and it opens just above or below the button.</summary>
    [AvaloniaFact]
    public async Task SettingOn_TheMoreMenu_OpensAgainstTheScaledButton()
    {
        var vm = MakeSongViewModel();
        vm.Settings.MiniPlayerScaleControls = true;
        var (win, _) = await OpenIn(Mode.FullArtwork, vm);
        try
        {
            await ResizeTo(win, 1000, 800);
            Assert.Equal(1.6, win.ChromeScale);
            var more = win.FindControl<Button>("LargeMoreButton")!;
            var r = Bounds(win, more);
            Assert.Equal(30 * 1.6, r.Width, 0.6);
            more.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent, more));
            await PumpFor(400);
            var popup = win.FindControl<Avalonia.Controls.Primitives.Popup>("MorePopup")!;
            Assert.True(popup.IsOpen);
            Assert.Same(more, popup.PlacementTarget);
            var card = win.FindControl<Border>("MenuCard")!;
            var cardTop = TopLevel.GetTopLevel(card)!;
            var cardScreen = cardTop.PointToScreen(card.TranslatePoint(default, cardTop)!.Value);
            var cardRightScreen = cardTop.PointToScreen(card.TranslatePoint(new Point(card.Bounds.Width, 0), cardTop)!.Value);
            var buttonTopLeft = win.PointToScreen(r.TopLeft);
            var buttonBottomRight = win.PointToScreen(r.BottomRight);
            Assert.InRange(cardRightScreen.X, buttonBottomRight.X - 2, buttonBottomRight.X + 2);
            var below = Math.Abs(cardScreen.Y - (buttonBottomRight.Y + 6)) <= 2;
            var cardBottom = cardTop.PointToScreen(card.TranslatePoint(new Point(0, card.Bounds.Height), cardTop)!.Value).Y;
            var above = Math.Abs(cardBottom - (buttonTopLeft.Y - 6)) <= 2;
            Assert.True(below || above, $"card {cardScreen} .. {cardBottom}, button {buttonTopLeft} .. {buttonBottomRight}");
            popup.IsOpen = false;
            await PumpFor(200);
        }
        finally
        {
            win.Close();
            vm.Dispose();
        }
    }

    // ── Pictures (explicit) ───────────────────────────────────────

    /// <summary>Pictures of the grid (NOCTIS_TEST_SKIA=1, NOCTIS_MINI_SCALE_SHOTS=dir): every mode at
    /// every size with a playing song (long title and artist, explicit, synced lyrics, a cover),
    /// Full Artwork's hover chrome held up; defects.txt lists what the bounds check found.</summary>
    [AvaloniaFact]
    public async Task GridShots()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_MINI_SCALE_SHOTS");
        if (Environment.GetEnvironmentVariable("NOCTIS_TEST_SKIA") != "1" || string.IsNullOrEmpty(dir))
            Assert.Skip("needs real Skia rendering (NOCTIS_TEST_SKIA=1) and NOCTIS_MINI_SCALE_SHOTS");
        Directory.CreateDirectory(dir);
        var songDir = Path.Combine(dir, "song");
        Directory.CreateDirectory(songDir);
        var lrc = string.Join("\n", Enumerable.Range(0, 40).Select(i =>
            $"[{i * 3 / 60:00}:{i * 3 % 60:00}.00]" + (i % 3 == 0 ? "Say so, say so, I can feel it now" : i % 3 == 1 ? "Line number " + i + " of the song" : "Dancing in the light")));
        await File.WriteAllTextAsync(Path.Combine(songDir, "song.lrc"), lrc);
        var cover = Path.Combine(songDir, "cover.png");
        using (var bmp = new SkiaSharp.SKBitmap(600, 600))
        {
            using (var canvas = new SkiaSharp.SKCanvas(bmp))
            {
                canvas.Clear(new SkiaSharp.SKColor(0xC0, 0x39, 0x2B));
                using var paint = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0xF1, 0xC4, 0x0F), IsAntialias = true };
                canvas.DrawCircle(300, 300, 220, paint);
                using var inner = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0x2E, 0x86, 0xC1), IsAntialias = true };
                canvas.DrawCircle(300, 300, 110, inner);
            }
            using var img = SkiaSharp.SKImage.FromBitmap(bmp);
            using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(cover, data.ToArray());
        }
        var (lyrics, player) = LyricsPageGenreLinkTests.MakeLyrics();
        player.Duration = TimeSpan.FromMinutes(3);
        player.CurrentTrack = new Track
        {
            Id = Guid.NewGuid(),
            Title = "An Extraordinarily Long Song Title That Never Seems To End (Extended Remix)",
            Artist = "The Very Long Named Artist Collective feat. Somebody Else Entirely",
            Album = "Album", FilePath = Path.Combine(songDir, "song.mp3"), Duration = TimeSpan.FromMinutes(3), IsExplicit = true,
        };
        player.CurrentArtPath = cover;
        player.AlbumArt = Noctis.Services.ArtworkCache.LoadAndCache(cover, 512);
        lyrics.SetLyricsSurfaceVisible(true);
        lyrics.EnsureLyricsForCurrentTrack();
        await PumpUntil(() => lyrics.IsSynced && lyrics.LyricLines.Count > 30);
        player.Position = TimeSpan.FromSeconds(13);
        var report = new List<string>();
        var only = Environment.GetEnvironmentVariable("NOCTIS_MINI_SCALE_MODES");

        foreach (var mode in Enum.GetValues<Mode>())
        {
            if (!string.IsNullOrEmpty(only) && !only.Split(',').Contains(mode.ToString())) continue;
            // Fresh settings per mode: Full Artwork / Lyrics below persist and would open the next one in them.
            var modeSettings = MakeViewModel().Settings;
            // NOCTIS_MINI_SCALE_ON=1: the pictures with Settings ▸ "Scale Controls With Window Size" on.
            modeSettings.MiniPlayerScaleControls = Environment.GetEnvironmentVariable("NOCTIS_MINI_SCALE_ON") == "1";
            var vm = new MiniPlayerViewModel(player, lyrics, modeSettings, new FakeLibraryService());
            var (win, _) = await OpenIn(mode, vm);
            try
            {
                foreach (var (w, h) in Grid[mode])
                {
                    await ResizeTo(win, w, h);
                    if (mode == Mode.FullArtwork)
                        win.FindControl<Panel>("LargeIconFormRoot")!.Classes.Add("chrome-hold");
                    await PumpFor(700);
                    var name = $"{mode}-{w:0}x{h:0}";
                    win.CaptureRenderedFrame()!.Save(Path.Combine(dir, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                    var defects = Defects(win, mode);
                    report.Add($"{name} (client {win.ClientSize.Width:0}x{win.ClientSize.Height:0}, form {vm.Form}): {(defects.Count == 0 ? "clean" : defects.Count + " defects")}");
                    report.AddRange(defects.Select(d => "    " + d));
                    if (Environment.GetEnvironmentVariable("NOCTIS_MINI_SCALE_BOUNDS") == "1")
                    {
                        var (host, _) = HostOf(win, mode);
                        report.AddRange(Chrome(win, host).Select(x => $"      {x.Name} {Fmt(x.R)}"));
                    }
                }
            }
            finally
            {
                win.Close();
                vm.Dispose();
            }
        }
        await File.WriteAllLinesAsync(Path.Combine(dir, "defects.txt"), report);
    }

    /// <summary>Picture of Settings ▸ Mini Player with the new row (NOCTIS_TEST_SKIA=1,
    /// NOCTIS_MINI_SCALE_SHOTS=dir), on Dark and Light.</summary>
    [AvaloniaFact]
    public async Task SettingsRowShot()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_MINI_SCALE_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir))
            Assert.Skip("needs real Skia rendering (NOCTIS_TEST_SKIA=1) and NOCTIS_MINI_SCALE_SHOTS");
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        foreach (var light in new[] { false, true })
        {
            var settings = MakeViewModel().Settings;
            // Layout B (owner 12-19): the card is Player's Mini player sub-tab.
            settings.ShowSettingsTab(SettingsViewModel.TabPlayer, SettingsViewModel.SubPlayerMini);
            var view = new SettingsView { DataContext = settings };
            var window = new Window
            {
                Width = 1100, Height = 1400, Content = view,
                RequestedThemeVariant = light ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark,
                Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(light ? "#F2F2F2" : "#141414")),
            };
            try
            {
                window.Show();
                ArtistOverviewShotsTests.Pump(800);
                var card = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "MiniPlayerSectionCard");
                Assert.True(card.IsEffectivelyVisible);
                var sv = view.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "SettingsScrollViewer");
                var top = card.TranslatePoint(new Point(0, 0), sv)!.Value.Y;
                sv.Offset = new Vector(0, Math.Max(0, sv.Offset.Y + top - 60));
                ArtistOverviewShotsTests.Pump(600);
                var origin = card.TranslatePoint(new Point(0, 0), window)!.Value;
                var full = Path.Combine(dir, "_settings-full.png");
                window.CaptureRenderedFrame()!.Save(full);
                using (var bmp = SkiaSharp.SKBitmap.Decode(full))
                {
                    var rect = SkiaSharp.SKRectI.Intersect(new SkiaSharp.SKRectI((int)origin.X - 14, (int)origin.Y - 50,
                        (int)(origin.X + card.Bounds.Width + 14), (int)(origin.Y + card.Bounds.Height + 14)), new SkiaSharp.SKRectI(0, 0, bmp.Width, bmp.Height));
                    using var sub = new SkiaSharp.SKBitmap(rect.Width, rect.Height);
                    bmp.ExtractSubset(sub, rect);
                    using var img = SkiaSharp.SKImage.FromBitmap(sub);
                    using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                    await File.WriteAllBytesAsync(Path.Combine(dir, light ? "Settings mini player Light.png" : "Settings mini player.png"), data.ToArray());
                }
                File.Delete(full);
            }
            finally
            {
                window.Close();
            }
        }
    }
}
