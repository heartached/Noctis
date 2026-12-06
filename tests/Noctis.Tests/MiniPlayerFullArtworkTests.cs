using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-04 (Mantis, Linux): "Can we make Full Artwork actually full artwork". "…" ▸ Full
/// Artwork jumped to the 340x520 tall card, which fills itself with the cover (a square cover
/// lost a third of its width), the window stopped at 960x840, and growing it past 540 wide
/// turned it into the lyrics split. Full Artwork is now a mode: the whole cover at any size,
/// the controls on hover, no form change on resize, and it comes back after a restart.
/// </summary>
[Collection("MetadataServiceStatics")]
public class MiniPlayerFullArtworkTests
{

    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    internal static void EnsureAppResources()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("SearchIcon", null, out _)) return;
        app.Resources.MergedDictionaries.Add(new ResourceInclude((Uri?)null)
        {
            Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml"),
        });
    }

    internal static MiniPlayerViewModel MakeViewModel(SettingsViewModel? settings = null, PlayerViewModel? player = null)
    {
        EnsureAppResources();
        var library = new FakeLibraryService();
        player ??= new PlayerViewModel(new FakeAudioPlayer(), library, new TestPersistenceService(), new FakeAnimatedCoverService());
        settings ??= new SettingsViewModel(new TestPersistenceService(), library, new NoOpPlayHistoryService());
        return new MiniPlayerViewModel(player, LongLyricsKit.MakeViewModel(player), settings, library);
    }

    internal static async Task PumpFor(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(8);
        }
    }

    internal static async Task PumpUntil(Func<bool> done, int budgetMs = 4000)
    {
        var end = Environment.TickCount64 + budgetMs;
        while (!done() && Environment.TickCount64 < end)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(8);
        }
    }

    /// <summary>Waits for a glide to reach its size, then for its last frames: the eased size
    /// rounds onto the target before the 280 ms are over, and what lands with the glide
    /// (the classic size cap, the end of Full Artwork) comes after.</summary>
    internal static async Task Landed(Func<bool> done)
    {
        await PumpUntil(done);
        await PumpFor(350);
    }

    internal static bool SizeIs(Window win, double w, double h) =>
        Math.Abs(win.Width - w) <= 1.0 && Math.Abs(win.Height - h) <= 1.0;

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
        var (fw, fh) = expected ?? MiniPlayerViewModel.FullArtworkSize;
        vm.ToggleFullArtworkCommand.Execute(null);
        await Landed(() => vm.Form == MiniPlayerForm.LargeIcon && SizeIs(win, fw, fh));
        Assert.True(vm.IsFullArtworkActive);
        Assert.True(SizeIs(win, fw, fh), $"expected {fw}x{fh}, was {win.Width}x{win.Height}");
    }

    [AvaloniaFact]
    public async Task GrowingTheWindow_KeepsTheWholeCover_PastTheOldLimits()
    {
        var (win, vm) = await Open(340, 432);
        try
        {
            Assert.Equal(MiniPlayerForm.Card, vm.Form);
            await TurnOn(win, vm);

            var art = win.FindControl<CachedImage>("LargeArtImage")!;
            Assert.Equal(Stretch.Uniform, art.Stretch);
            Assert.True(win.FindControl<Panel>("LargeIconFormRoot")!.Classes.Contains("full-art"));
            Assert.True(double.IsPositiveInfinity(win.MaxWidth));
            Assert.True(double.IsPositiveInfinity(win.MaxHeight));

            // The size that used to be the lyrics split (and past the old 960x840 cap).
            Assert.Equal(MiniPlayerForm.Lyrics, MiniPlayerViewModel.ComputeForm(1400, 1100));
            win.Width = 1400;
            win.Height = 1100;
            await PumpFor(400);
            Assert.Equal(MiniPlayerForm.LargeIcon, vm.Form);
            Assert.Equal(1400, win.ClientSize.Width, 1.0);
            Assert.Equal(1100, win.ClientSize.Height, 1.0);
            // A tiling window manager's wide tile: still the cover.
            vm.UpdateFromSize(1900, 500);
            Assert.Equal(MiniPlayerForm.LargeIcon, vm.Form);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task TurningItOff_GlidesBackToTheCardItCameFrom_WithoutPassingThroughLyrics()
    {
        var (win, vm) = await Open(360, 440);
        try
        {
            Assert.Equal(MiniPlayerForm.Card, vm.Form);
            await TurnOn(win, vm);
            win.Width = 1000;
            win.Height = 1000;
            await PumpFor(300);

            var seen = new List<MiniPlayerForm>();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MiniPlayerViewModel.Form)) seen.Add(vm.Form); };
            vm.ToggleFullArtworkCommand.Execute(null);
            await Landed(() => vm.Form == MiniPlayerForm.Card && SizeIs(win, 360, 440));

            Assert.Equal(MiniPlayerForm.Card, vm.Form);
            Assert.True(SizeIs(win, 360, 440), $"was {win.Width}x{win.Height}");
            Assert.DoesNotContain(MiniPlayerForm.Lyrics, seen);
            Assert.False(vm.IsFullArtworkMode);
            Assert.False(vm.Settings.MiniPlayerFullArtwork);
            Assert.Equal(960, win.MaxWidth);
            Assert.Equal(840, win.MaxHeight);
            Assert.Equal(160, win.MinWidth);
            Assert.Equal(Stretch.UniformToFill, win.FindControl<CachedImage>("LargeArtImage")!.Stretch);
            Assert.False(win.FindControl<Panel>("LargeIconFormRoot")!.Classes.Contains("full-art"));

            // On again: the size it was left at this session, not the default one.
            await TurnOn(win, vm, (1000, 1000));
        }
        finally { win.Close(); }
    }

    // From the tall card at 549 wide (its own band keeps it short of the lyrics split, the raw
    // thresholds do not): turning Full Artwork off lands on that tall card again.
    [AvaloniaFact]
    public async Task TurningItOff_FromTheWidestTallCard_LandsOnTheTallCard()
    {
        var (win, vm) = await Open(340, 520);
        try
        {
            win.Width = 549;
            win.Height = 840;
            await PumpFor(300);
            Assert.Equal(MiniPlayerForm.LargeIcon, vm.Form);
            Assert.Equal(MiniPlayerForm.Lyrics, MiniPlayerViewModel.ComputeForm(549, 840));

            await TurnOn(win, vm);
            vm.ToggleFullArtworkCommand.Execute(null);
            await Landed(() => !vm.IsFullArtworkMode && SizeIs(win, 549, 840));
            Assert.Equal(MiniPlayerForm.LargeIcon, vm.Form);
            Assert.Equal(Stretch.UniformToFill, win.FindControl<CachedImage>("LargeArtImage")!.Stretch);
        }
        finally { win.Close(); }
    }

    // The mode and its size are kept (per computer, with the placement), and the window opens
    // its limits before MainWindow clamps the stored size to them.
    [AvaloniaFact]
    public async Task ItComesBackAfterARestart_AtItsSize()
    {
        Assert.Contains(nameof(AppSettings.MiniPlayerFullArtwork), PersistenceService.ComputerLocalSettings);

        var first = MakeViewModel();
        var (win, vm) = await Open(340, 432, first);
        try
        {
            await TurnOn(win, vm);
            win.Width = 1200;
            win.Height = 1000;
            await PumpFor(400);
        }
        finally { win.Close(); }
        await PumpFor(300);
        first.Dispose();

        var saved = first.Settings.GetSettings();
        Assert.True(saved.MiniPlayerFullArtwork);
        Assert.Equal(1200, saved.MiniPlayerWidth!.Value, 1.0);

        // MainWindow.RestoreMiniPlayerPlacement, as it runs: new VM, window, clamp, size, form.
        var second = MakeViewModel(first.Settings, first.Player);
        Assert.Equal(MiniPlayerForm.LargeIcon, second.Form);
        var reopened = new MiniPlayerWindow { DataContext = second };
        var w = Math.Clamp(saved.MiniPlayerWidth!.Value, reopened.MinWidth, reopened.MaxWidth);
        var h = Math.Clamp(saved.MiniPlayerHeight!.Value, reopened.MinHeight, reopened.MaxHeight);
        reopened.Width = w;
        reopened.Height = h;
        second.UpdateFromSize(w, h);
        reopened.Show();
        await PumpFor(300);
        try
        {
            Assert.Equal(MiniPlayerForm.LargeIcon, second.Form);
            Assert.True(second.IsFullArtworkActive);
            Assert.Equal(1200, reopened.ClientSize.Width, 1.0);
            Assert.Equal(1000, reopened.ClientSize.Height, 1.0);
            Assert.Equal(Stretch.Uniform, reopened.FindControl<CachedImage>("LargeArtImage")!.Stretch);
        }
        finally { reopened.Close(); }
    }

    // The cover alone; the controls and their frost come up on hover and stay while a drawer
    // (or the "…" menu) is open. The tall card reached by size keeps them shown, as before.
    [AvaloniaFact]
    public async Task Controls_ShowOnHover_AndStayWhileADrawerIsOpen()
    {
        var (win, vm) = await Open(340, 520);
        try
        {
            Assert.Equal(MiniPlayerForm.LargeIcon, vm.Form);
            Assert.False(vm.IsFullArtworkActive);
            var controls = win.FindControl<Grid>("LargeControls")!;
            var frost = win.FindControl<Panel>("LargeFrostBand")!;
            Assert.Equal(1, controls.Opacity);

            await TurnOn(win, vm);
            // Headless geometry cannot hit-test RootPanel's rounded clip (nothing under it is ever
            // hit, measured: the hit stops at RootBorder); the real window's clip is a plain
            // rounded rect. Lift it so the pointer reaches the card as it does on screen.
            win.FindControl<Panel>("RootPanel")!.Clip = null;
            win.MouseMove(new Point(-50, -50));
            await PumpFor(400);
            Assert.Equal(0, controls.Opacity);
            Assert.Equal(0, frost.Opacity);

            win.MouseMove(new Point(200, 200));
            await PumpFor(400);
            Assert.Equal(1, controls.Opacity);
            Assert.Equal(1, frost.Opacity);

            win.MouseMove(new Point(-50, -50));
            await PumpFor(400);
            Assert.Equal(0, controls.Opacity);

            vm.ToggleQueueDrawerCommand.Execute(null);
            await PumpFor(500);
            Assert.True(win.FindControl<Panel>("LargeIconFormRoot")!.Classes.Contains("chrome-hold"));
            Assert.Equal(1, controls.Opacity);
            vm.CloseDrawerCommand.Execute(null);
            await PumpFor(500);
            Assert.Equal(0, controls.Opacity);
        }
        finally { win.Close(); }
    }

    // Lyrics from Full Artwork, then Hide Lyrics: back to the full cover at its size, and
    // turning Full Artwork off from there still hands back the card it started from.
    [AvaloniaFact]
    public async Task LyricsFromFullArtwork_HideLyricsReturnsToIt()
    {
        var (win, vm) = await Open(340, 432);
        try
        {
            await TurnOn(win, vm);
            win.Width = 900;
            win.Height = 900;
            await PumpFor(300);

            var (lw, lh) = MiniPlayerViewModel.CanonicalSize(MiniPlayerForm.Lyrics);
            vm.ToggleLyricsFormCommand.Execute(null);
            await Landed(() => vm.Form == MiniPlayerForm.Lyrics && SizeIs(win, lw, lh));
            Assert.Equal(MiniPlayerForm.Lyrics, vm.Form);
            Assert.False(vm.IsFullArtworkMode);
            Assert.Equal(960, win.MaxWidth);
            Assert.True(vm.ShowFullArtworkMenuItem);

            vm.ToggleLyricsFormCommand.Execute(null);
            await Landed(() => vm.Form == MiniPlayerForm.LargeIcon && SizeIs(win, 900, 900));
            Assert.True(vm.IsFullArtworkActive);
            Assert.True(SizeIs(win, 900, 900), $"was {win.Width}x{win.Height}");

            vm.ToggleFullArtworkCommand.Execute(null);
            await Landed(() => vm.Form == MiniPlayerForm.Card && SizeIs(win, 340, 432));
            Assert.Equal(MiniPlayerForm.Card, vm.Form);
            Assert.True(SizeIs(win, 340, 432), $"was {win.Width}x{win.Height}");
        }
        finally { win.Close(); }
    }

    // A fixed design keeps the classic limits; Classic brings Full Artwork back at its size.
    [AvaloniaFact]
    public async Task ADesign_SetsItAside_AndClassicBringsItBack()
    {
        var (win, vm) = await Open(340, 432);
        try
        {
            await TurnOn(win, vm);
            // Past the classic 960x840 cap: the design must not clamp the size it hands back.
            win.Width = 1300;
            win.Height = 1000;
            await PumpFor(300);

            vm.SetDesignCommand.Execute("Sleeve");
            var (sw, sh) = MiniPlayerViewModel.CanonicalSize(MiniPlayerForm.Sleeve);
            await Landed(() => vm.Form == MiniPlayerForm.Sleeve && SizeIs(win, sw, sh));
            Assert.Equal(MiniPlayerForm.Sleeve, vm.Form);
            Assert.False(vm.IsFullArtworkActive);
            Assert.False(vm.ShowFullArtworkMenuItem);
            Assert.Equal(960, win.MaxWidth);

            vm.SetDesignCommand.Execute("Classic");
            await Landed(() => vm.Form == MiniPlayerForm.LargeIcon && SizeIs(win, 1300, 1000));
            Assert.Equal(MiniPlayerForm.LargeIcon, vm.Form);
            Assert.True(vm.IsFullArtworkActive);
            Assert.True(SizeIs(win, 1300, 1000), $"was {win.Width}x{win.Height}");
            Assert.True(double.IsPositiveInfinity(win.MaxWidth));
        }
        finally { win.Close(); }
    }
}
