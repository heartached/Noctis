using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using static Noctis.Tests.MiniPlayerFullArtworkTests;

namespace Noctis.Tests;

/// <summary>
/// GitHub #272 (edit): "a lyric rectangle under the mini player, resizable and adjustable". "…" ▸
/// Lyrics below stacks the lyrics form: the controls on top, the synced lyrics in a tall panel
/// under them (the same lyric list, scroller and empty state as the split: the window only moves
/// the parts of LyricsFormRoot). A mode like Full Artwork: free resizing within its floor never
/// picks another form, it has its own remembered size, and it comes back after a restart.
/// </summary>
[Collection("MetadataServiceStatics")]
public class MiniPlayerLyricsBelowTests
{
    private static async Task<(MiniPlayerWindow Win, MiniPlayerViewModel Vm)> Open(double w, double h, MiniPlayerViewModel? vm = null)
    {
        vm ??= MakeViewModel();
        var win = new MiniPlayerWindow { DataContext = vm, Width = w, Height = h };
        win.Show();
        await PumpFor(250);
        return (win, vm);
    }

    private static async Task TurnOn(MiniPlayerWindow win, MiniPlayerViewModel vm, (double W, double H)? expected = null)
    {
        var (bw, bh) = expected ?? MiniPlayerViewModel.LyricsBelowSize;
        vm.ToggleLyricsShapeCommand.Execute(null);
        await Landed(() => vm.IsLyricsBelow && SizeIs(win, bw, bh));
        Assert.True(vm.IsLyricsBelow);
        Assert.Equal(MiniPlayerForm.Lyrics, vm.Form);
        Assert.True(SizeIs(win, bw, bh), $"expected {bw}x{bh}, was {win.Width}x{win.Height}");
    }

    private static void AssertStacked(MiniPlayerWindow win, bool stacked)
    {
        var root = win.FindControl<Grid>("LyricsFormRoot")!;
        var pane = win.FindControl<Panel>("LyricsPane")!;
        Assert.Equal(stacked ? 1 : 2, root.ColumnDefinitions.Count);
        Assert.Equal(stacked ? 2 : 0, root.RowDefinitions.Count);
        Assert.Equal(stacked ? 1 : 0, Grid.GetRow(pane));
        Assert.Equal(stacked ? 0 : 1, Grid.GetColumn(pane));
        Assert.Equal(stacked, root.Classes.Contains("lyrics-below"));
        // The split gets its cover column back exactly (layers, inset, no thumb).
        Assert.Equal(!stacked, win.FindControl<Panel>("LyricsArtLayers")!.IsVisible);
        Assert.Equal(stacked, win.FindControl<Border>("LyricsBelowThumb")!.IsVisible);
        Assert.Equal(stacked ? 2 : 1, Grid.GetRowSpan(win.FindControl<Panel>("LyricsBackdrop")!));
        Assert.Equal(stacked ? new Thickness(14, 12, 14, 10) : new Thickness(12, 0, 12, 10),
            win.FindControl<Grid>("LyricsArtControls")!.Margin);
    }

    // The default size is the issue's picture: the bar's width, the lyrics about four of its
    // heights under it. The header is the bar (cover thumb, title, heart, "…", seek, transport)
    // over the lyrics backdrop, which runs under it; the lyrics fill the rest.
    [AvaloniaFact]
    public async Task FromTheBar_ItOpensTall_WithTheControlsOnTopAndTheLyricsBelow()
    {
        var (win, vm) = await Open(420, 188);
        try
        {
            Assert.Equal(MiniPlayerForm.Bar, vm.Form);
            Assert.Equal(420, MiniPlayerViewModel.LyricsBelowSize.Width);
            Assert.InRange(MiniPlayerViewModel.LyricsBelowSize.Height, 188 * 3.5, 188 * 4.5);
            await TurnOn(win, vm);
            await PumpFor(200);
            AssertStacked(win, true);

            var header = win.FindControl<Panel>("LyricsArtColumn")!;
            var scroll = win.FindControl<ScrollViewer>("LyricsScroll")!;
            var controls = win.FindControl<Grid>("LyricsArtControls")!;
            var backdrop = win.FindControl<Panel>("LyricsBackdrop")!;
            // About the bar's own height (188 with its insets), sized by its controls.
            Assert.InRange(header.Bounds.Height, 130, 188);
            Assert.Equal(win.ClientSize.Width, header.Bounds.Width, 5.0); // inside the card's border
            Assert.True(win.FindControl<Border>("LyricsBelowThumb")!.IsEffectivelyVisible);
            Assert.False(win.FindControl<Panel>("LyricsArtLayers")!.IsVisible);
            Assert.Equal(2, Grid.GetRowSpan(backdrop));
            // Every control fits inside the header (nothing clipped at its top).
            Assert.True(controls.Bounds.Top >= 0, $"controls start at {controls.Bounds.Top}");
            // The lyrics sit under the header and take the rest of the window.
            var top = scroll.TranslatePoint(new Point(0, 0), win)!.Value.Y;
            Assert.True(top >= header.Bounds.Bottom, $"lyrics start at {top}, header ends at {header.Bounds.Bottom}");
            Assert.True(scroll.Bounds.Height > 450, $"lyrics {scroll.Bounds.Height} tall");
            Assert.True(scroll.Bounds.Width > 360, $"lyrics {scroll.Bounds.Width} wide");
            Assert.Equal(MiniPlayerViewModel.LyricsBelowMinWidth, win.MinWidth);
            Assert.Equal(MiniPlayerViewModel.LyricsBelowMinHeight, win.MinHeight);
            Assert.True(double.IsPositiveInfinity(win.MaxHeight));
        }
        finally { win.Close(); }
    }

    // Free resizing keeps it (the raw thresholds call these sizes the tall card, the lyrics split
    // or the bar), and the floor keeps the header and a few lines.
    [AvaloniaFact]
    public async Task Resizing_NeverPicksAnotherForm()
    {
        var (win, vm) = await Open(340, 432);
        try
        {
            await TurnOn(win, vm);
            foreach (var (w, h, raw) in new[]
                     {
                         (360.0, 1000.0, MiniPlayerForm.LargeIcon),
                         (700.0, 500.0, MiniPlayerForm.Lyrics),
                         (300.0, 400.0, MiniPlayerForm.LargeIcon),
                     })
            {
                Assert.Equal(raw, MiniPlayerViewModel.ComputeForm(w, h));
                win.Width = w;
                win.Height = h;
                await PumpFor(200);
                Assert.Equal(MiniPlayerForm.Lyrics, vm.Form);
                Assert.True(vm.IsLyricsBelow);
            }
            // A drag below the floor stops at it.
            win.Width = 200;
            win.Height = 200;
            await PumpFor(200);
            Assert.Equal(MiniPlayerViewModel.LyricsBelowMinWidth, win.ClientSize.Width, 1.0);
            Assert.Equal(MiniPlayerViewModel.LyricsBelowMinHeight, win.ClientSize.Height, 1.0);
            // A tiling window manager's tile: still the lyrics below.
            vm.UpdateFromSize(1900, 300);
            Assert.True(vm.IsLyricsBelow);
        }
        finally { win.Close(); }
    }

    // Hide Lyrics glides back to the bar it came from, never passing through the tall card or the
    // card (a tall narrow window reads as them), with the classic limits back.
    [AvaloniaFact]
    public async Task HideLyrics_GlidesBackToTheBar_WithoutTheFormsInBetween()
    {
        var (win, vm) = await Open(420, 188);
        try
        {
            await TurnOn(win, vm);
            win.Height = 900;
            await PumpFor(300);

            var seen = new List<MiniPlayerForm>();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MiniPlayerViewModel.Form)) seen.Add(vm.Form); };
            Assert.Equal("Hide Lyrics", vm.LyricsMenuLabel);
            vm.ToggleLyricsFormCommand.Execute(null);
            await Landed(() => vm.Form == MiniPlayerForm.Bar && SizeIs(win, 420, 188));

            Assert.Equal(new[] { MiniPlayerForm.Bar }, seen);
            Assert.False(vm.IsLyricsBelowMode);
            Assert.False(vm.Settings.MiniPlayerLyricsBelow);
            Assert.Equal(160, win.MinWidth);
            Assert.Equal(140, win.MinHeight);
            Assert.Equal(960, win.MaxWidth);
            Assert.Equal(840, win.MaxHeight);
            AssertStacked(win, false);
        }
        finally { win.Close(); }
    }

    // The two shapes swap from the menu's second lyrics row; Hide Lyrics after both still goes
    // back to the card the lyrics were opened from.
    [AvaloniaFact]
    public async Task TheShapes_Swap_AndHideLyricsReturnsToTheCard()
    {
        var (win, vm) = await Open(340, 432);
        try
        {
            Assert.Equal(MiniPlayerForm.Card, vm.Form);
            Assert.Equal("Lyrics below", vm.LyricsShapeMenuLabel);
            var (lw, lh) = MiniPlayerViewModel.CanonicalSize(MiniPlayerForm.Lyrics);
            vm.ToggleLyricsFormCommand.Execute(null);
            await Landed(() => vm.Form == MiniPlayerForm.Lyrics && SizeIs(win, lw, lh));
            Assert.False(vm.IsLyricsBelow);
            Assert.Equal("Lyrics below", vm.LyricsShapeMenuLabel);

            await TurnOn(win, vm);
            Assert.Equal("Lyrics beside", vm.LyricsShapeMenuLabel);
            AssertStacked(win, true);

            var seen = new List<MiniPlayerForm>();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MiniPlayerViewModel.Form)) seen.Add(vm.Form); };
            vm.ToggleLyricsShapeCommand.Execute(null);
            await Landed(() => !vm.IsLyricsBelowMode && SizeIs(win, lw, lh));
            Assert.Equal(MiniPlayerForm.Lyrics, vm.Form);
            Assert.Empty(seen); // the split all the way: no tall card on the way
            AssertStacked(win, false);
            Assert.Equal(960, win.MaxWidth);

            vm.ToggleLyricsFormCommand.Execute(null);
            await Landed(() => vm.Form == MiniPlayerForm.Card && SizeIs(win, 340, 432));
            Assert.Equal(MiniPlayerForm.Card, vm.Form);
        }
        finally { win.Close(); }
    }

    // Kept per computer with its own size, next to the classic size it was entered from; the
    // window reopens in it, and Hide Lyrics after the restart goes back to that classic size.
    [AvaloniaFact]
    public async Task ItComesBackAfterARestart_AtItsSize()
    {
        Assert.Contains(nameof(AppSettings.MiniPlayerLyricsBelow), PersistenceService.ComputerLocalSettings);
        Assert.Contains(nameof(AppSettings.MiniPlayerLyricsBelowWidth), PersistenceService.ComputerLocalSettings);
        Assert.Contains(nameof(AppSettings.MiniPlayerLyricsBelowHeight), PersistenceService.ComputerLocalSettings);
        Assert.Contains(nameof(AppSettings.MiniPlayerLyricsBelow), SettingsViewModel.ResetKeptSettings);

        var (win, vm) = await Open(420, 188);
        await TurnOn(win, vm);
        win.Width = 380;
        win.Height = 900;
        await PumpFor(400);
        await CloseFor(win, vm);

        var saved = vm.Settings.GetSettings();
        Assert.True(saved.MiniPlayerLyricsBelow);
        Assert.Equal(380, saved.MiniPlayerLyricsBelowWidth!.Value, 1.0);
        Assert.Equal(900, saved.MiniPlayerLyricsBelowHeight!.Value, 1.0);
        Assert.Equal(420, saved.MiniPlayerWidth!.Value, 1.0);
        Assert.Equal(188, saved.MiniPlayerHeight!.Value, 1.0);

        var (reopened, second) = await Reopen(vm);
        try
        {
            Assert.True(second.IsLyricsBelow);
            Assert.Equal(MiniPlayerForm.Lyrics, second.Form);
            Assert.Equal(380, reopened.ClientSize.Width, 1.0);
            Assert.Equal(900, reopened.ClientSize.Height, 1.0);
            AssertStacked(reopened, true);

            second.ToggleLyricsFormCommand.Execute(null);
            await Landed(() => !second.IsLyricsBelowMode && SizeIs(reopened, 420, 188));
            Assert.Equal(MiniPlayerForm.Bar, second.Form);
        }
        finally { reopened.Close(); }
    }

    // Full Artwork takes the place of the lyrics; turning it off goes back to what the lyrics were
    // opened from (the tall panel would read as the tall card).
    [AvaloniaFact]
    public async Task FullArtwork_FromLyricsBelow_AndOffAgain_ReturnsToTheCard()
    {
        var (win, vm) = await Open(340, 432);
        try
        {
            await TurnOn(win, vm);
            vm.ToggleFullArtworkCommand.Execute(null);
            await Landed(() => vm.IsFullArtworkActive && SizeIs(win, 400, 400));
            Assert.False(vm.IsLyricsBelowMode);
            Assert.Equal(MiniPlayerForm.LargeIcon, vm.Form);
            AssertStacked(win, false);

            vm.ToggleFullArtworkCommand.Execute(null);
            await Landed(() => !vm.IsFullArtworkMode && SizeIs(win, 340, 432));
            Assert.Equal(MiniPlayerForm.Card, vm.Form);
        }
        finally { win.Close(); }
    }

    // Lyrics below from Full Artwork: Hide Lyrics hands the full cover back at its size.
    [AvaloniaFact]
    public async Task FromFullArtwork_HideLyricsReturnsToIt()
    {
        var (win, vm) = await Open(340, 432);
        try
        {
            vm.ToggleFullArtworkCommand.Execute(null);
            await Landed(() => vm.IsFullArtworkActive && SizeIs(win, 400, 400));
            win.Width = 700;
            win.Height = 700;
            await PumpFor(300);

            await TurnOn(win, vm);
            Assert.False(vm.IsFullArtworkMode);

            vm.ToggleLyricsFormCommand.Execute(null);
            await Landed(() => vm.IsFullArtworkActive && SizeIs(win, 700, 700));
            Assert.Equal(MiniPlayerForm.LargeIcon, vm.Form);
            Assert.False(vm.IsLyricsBelowMode);
        }
        finally { win.Close(); }
    }

    // Every design: a design picked over it takes the window; Lyrics below from a design hands
    // the design back on Hide Lyrics.
    [AvaloniaTheory]
    [InlineData("Pill")]
    [InlineData("Sleeve")]
    public async Task Designs_TakeOver_AndComeBack(string design)
    {
        var (win, vm) = await Open(340, 432);
        try
        {
            await TurnOn(win, vm);
            var form = design == "Pill" ? MiniPlayerForm.Pill : MiniPlayerForm.Sleeve;
            var (dw, dh) = MiniPlayerViewModel.CanonicalSize(form);
            vm.SetDesignCommand.Execute(design);
            await Landed(() => vm.Form == form && SizeIs(win, dw, dh));
            Assert.Equal(form, vm.Form);
            Assert.False(vm.IsLyricsBelowMode);
            Assert.Equal(160, win.MinWidth);

            await TurnOn(win, vm);
            AssertStacked(win, true);
            vm.ToggleLyricsFormCommand.Execute(null);
            await Landed(() => vm.Form == form && SizeIs(win, dw, dh));
            Assert.Equal(form, vm.Form);
            Assert.False(vm.IsLyricsBelowMode);

            vm.SetDesignCommand.Execute("Classic");
            await PumpFor(500);
        }
        finally { win.Close(); }
    }

    // No lyrics for the song: the split's own empty state, in the panel under the controls.
    [AvaloniaFact]
    public async Task NoLyrics_ShowsTheSameEmptyState()
    {
        var (win, vm) = await Open(420, 188);
        try
        {
            await TurnOn(win, vm);
            Assert.True(vm.HasNoLyrics);
            var pane = win.FindControl<Panel>("LyricsPane")!;
            var empty = pane.Children.OfType<TextBlock>().Single();
            Assert.True(empty.IsEffectivelyVisible);
            var y = empty.TranslatePoint(new Point(0, 0), win)!.Value.Y;
            var headerBottom = win.FindControl<Panel>("LyricsArtColumn")!.Bounds.Bottom;
            Assert.True(y > headerBottom, $"empty state at {y}, header ends at {headerBottom}");
        }
        finally { win.Close(); }
    }

    /// <summary>Pictures for the report (NOCTIS_TEST_SKIA=1, NOCTIS_MINI_SHOTS=dir): Lyrics below at
    /// its default size, small and large, from each design, on Light, and the "…" menu with the
    /// window layer choice (from the bar and from Lyrics below).</summary>
    [AvaloniaFact]
    public async Task Shots()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_MINI_SHOTS");
        if (Environment.GetEnvironmentVariable("NOCTIS_TEST_SKIA") != "1" || string.IsNullOrEmpty(dir))
            Assert.Skip("needs real Skia rendering (NOCTIS_TEST_SKIA=1) and NOCTIS_MINI_SHOTS");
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
        player.CurrentTrack = new Track { Id = Guid.NewGuid(), Title = "Say So", Artist = "Doja Cat", Album = "Hot Pink", FilePath = Path.Combine(songDir, "song.mp3"), Duration = TimeSpan.FromMinutes(3) };
        player.CurrentArtPath = cover;
        player.AlbumArt = Noctis.Services.ArtworkCache.LoadAndCache(cover, 512);
        lyrics.SetLyricsSurfaceVisible(true);
        lyrics.EnsureLyricsForCurrentTrack();
        await PumpUntil(() => lyrics.IsSynced && lyrics.LyricLines.Count > 30);
        var settings = MakeViewModel().Settings;
        player.Position = TimeSpan.FromSeconds(13);

        async Task Save(TopLevel top, string name)
        {
            await PumpFor(900);
            top.CaptureRenderedFrame()!.Save(Path.Combine(dir, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        async Task Menu(MiniPlayerWindow win, string button, string name)
        {
            var more = win.FindControl<Button>(button)!;
            more.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent, more));
            await PumpFor(300);
            var popup = win.FindControl<Avalonia.Controls.Primitives.Popup>("MorePopup")!;
            await Save(popup.Child is { } card && TopLevel.GetTopLevel(card) is { } top && top != win ? top : win, name);
            popup.IsOpen = false;
            await PumpFor(300);
        }

        foreach (var (design, theme) in new[] { ("Classic", "dark"), ("Classic", "light"), ("Pill", "dark"), ("Sleeve", "dark") })
        {
            var vm = new MiniPlayerViewModel(player, lyrics, settings, new FakeLibraryService());
            var win = new MiniPlayerWindow
            {
                DataContext = vm, Width = 420, Height = 188,
                RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark,
            };
            win.Show();
            try
            {
                await PumpFor(400);
                if (design != "Classic")
                {
                    var form = design == "Pill" ? MiniPlayerForm.Pill : MiniPlayerForm.Sleeve;
                    vm.SetDesignCommand.Execute(design);
                    await Landed(() => vm.Form == form);
                    await PumpFor(400);
                }
                else
                {
                    await Save(win, $"bar-{theme}");
                    await Menu(win, "BarMoreButton", $"menu-bar-{theme}");
                }
                vm.ToggleLyricsShapeCommand.Execute(null);
                await Landed(() => vm.IsLyricsBelow && SizeIs(win, MiniPlayerViewModel.LyricsBelowSize.Width, MiniPlayerViewModel.LyricsBelowSize.Height));
                await Save(win, $"below-{design}-{theme}-default");
                if (design == "Classic" && theme == "dark")
                {
                    await Menu(win, "LyricsMoreButton", "menu-below-dark");
                    win.Width = MiniPlayerViewModel.LyricsBelowMinWidth;
                    win.Height = MiniPlayerViewModel.LyricsBelowMinHeight;
                    await Save(win, "below-Classic-dark-small");
                    win.Width = 640;
                    win.Height = 1000;
                    await Save(win, "below-Classic-dark-large");
                }
                vm.ToggleLyricsFormCommand.Execute(null);
                await PumpFor(600);
                if (design != "Classic")
                {
                    vm.SetDesignCommand.Execute("Classic");
                    await PumpFor(600);
                }
            }
            finally
            {
                win.Close();
                vm.Dispose();
            }
        }
    }
}
