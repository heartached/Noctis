using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #283: with playback stopped on the lyrics page the app cost about a third of a core
/// (live 11-30: a render-side thread at ~20% and the GPU driver at ~6%, the UI thread at 1%),
/// against ~1% paused mid-song. Stopped, the song sits at 0:00, where a song whose words start
/// late shows its intro dots as the active line, and the active dots breathe (an infinite
/// scale animation) - so the whole page was redrawn every frame for as long as it stayed
/// stopped; the same happened paused in an instrumental break. The dots now breathe only while
/// the song plays; stopped or paused they rest at full size.
/// 12-13: paused mid-breath they jumped back to full size (the animation was removed); now the
/// breath only stops advancing, so they keep their size and go on from it.
/// </summary>
public class IntroDotsRestTests
{
    private const string LateStartLrc = "[00:12.00]First words\n[00:15.00]Second line\n[00:18.00]Third line";

    private static async Task Frames(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
    }

    private static StackPanel Dots(LyricsView view) =>
        view.GetVisualDescendants().OfType<StackPanel>().First(p => p.Classes.Contains("interlude-dots") && p.IsEffectivelyVisible);

    private static async Task<List<double>> Scales(StackPanel dots, int ms)
    {
        var seen = new List<double>();
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            seen.Add(((ScaleTransform)dots.RenderTransform!).ScaleX);
            await Task.Delay(30);
        }
        return seen;
    }

    [AvaloniaTheory]
    [InlineData(PlaybackState.Stopped)]
    [InlineData(PlaybackState.Paused)]
    public async Task TheActiveIntroDots_RestWhileTheSongDoesNotPlay(PlaybackState state)
    {
        using var l = await LongLyricsWindowTests.LoadSidecar(LateStartLrc);
        var vm = l.Vm;
        var player = l.Player;
        player.State = state;
        LongLyricsWindowTests.PlayAt(vm, TimeSpan.Zero);
        Assert.True(vm.LyricLines[0].IsIntroPlaceholder && vm.LyricLines[0].IsActive, "the intro dots are the active line at 0:00");

        var view = new LyricsView { DataContext = vm };
        var window = new Window { Width = 1280, Height = 800, Content = view };
        window.Show();
        try
        {
            await Frames(300);
            var dots = Dots(view);
            var still = await Scales(dots, 1500);
            Assert.True(still.Max() - still.Min() < 0.001, $"{state}: the dots kept breathing ({still.Min():F3}..{still.Max():F3})");
            Assert.Equal(1.0, still[^1], 3);

            // Playing, they breathe as before.
            player.State = PlaybackState.Playing;
            var moving = await Scales(dots, 1500);
            Assert.True(moving.Max() - moving.Min() > 0.02, $"playing: the dots did not breathe ({moving.Min():F3}..{moving.Max():F3})");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Paused_mid_breath_the_dots_keep_their_size_and_go_on_from_there()
    {
        using var l = await LongLyricsWindowTests.LoadSidecar(LateStartLrc);
        var vm = l.Vm;
        var player = l.Player;
        player.State = PlaybackState.Playing;
        LongLyricsWindowTests.PlayAt(vm, TimeSpan.Zero);
        Assert.True(vm.LyricLines[0].IsIntroPlaceholder && vm.LyricLines[0].IsActive, "the intro dots are the active line at 0:00");

        var view = new LyricsView { DataContext = vm };
        var window = new Window { Width = 1280, Height = 800, Content = view };
        window.Show();
        try
        {
            await Frames(100);
            var dots = Dots(view);
            double Scale() => ((ScaleTransform)dots.RenderTransform!).ScaleX;

            // Well into the breath (1 → 0.88 over 2.1 s).
            var until = Environment.TickCount64 + 4000;
            while (Scale() > 0.95 && Environment.TickCount64 < until)
                await Frames(15);
            var beforePause = Scale();
            Assert.True(beforePause <= 0.95, $"precondition: the dots did not breathe in ({beforePause:F3})");

            player.State = PlaybackState.Paused;
            var held = await Scales(dots, 1000);
            Assert.True(Math.Abs(held[0] - beforePause) < 0.015,
                $"the dots jumped on pause: {beforePause:F3} → {held[0]:F3}");
            Assert.True(held.Max() - held.Min() < 0.001, $"paused, the dots kept breathing ({held.Min():F3}..{held.Max():F3})");

            // Playing again, the breath goes on from the held size.
            player.State = PlaybackState.Playing;
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(16);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Assert.True(Math.Abs(Scale() - held[^1]) < 0.015, $"the dots jumped on play: {held[^1]:F3} → {Scale():F3}");
            var moving = await Scales(dots, 1200);
            Assert.True(moving.Max() - moving.Min() > 0.02, $"playing again: the dots did not breathe ({moving.Min():F3}..{moving.Max():F3})");
        }
        finally
        {
            window.Close();
        }
    }
    /// <summary>The mini player's dots (same lines): paused they hold their size and nothing
    /// runs; playing they breathe, and paused again mid-breath they keep that size (they used an
    /// infinite style animation that ran on while paused).</summary>
    [AvaloniaFact]
    public async Task MiniPlayer_dots_hold_their_size_while_paused_and_breathe_while_playing()
    {
        using var l = await LongLyricsWindowTests.LoadSidecar(LateStartLrc);
        var vm = l.Vm;
        var player = l.Player;
        player.State = PlaybackState.Paused;
        LongLyricsWindowTests.PlayAt(vm, TimeSpan.Zero);
        Assert.True(vm.LyricLines[0].IsIntroPlaceholder && vm.LyricLines[0].IsActive, "the intro dots are the active line at 0:00");

        var app = Avalonia.Application.Current!;
        if (!app.Resources.TryGetResource("SearchIcon", null, out _))
            app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude((Uri?)null) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        var library = new FakeLibraryService();
        var settings = new Noctis.ViewModels.SettingsViewModel(new TestPersistenceService(), library, new ContentPackThemeTests.NoOpHistory());
        var mini = new Noctis.ViewModels.MiniPlayerViewModel(player, vm, settings, library);
        var win = new MiniPlayerWindow { DataContext = mini, Width = 340, Height = 432 };
        try
        {
            win.Show();
            await Frames(150);
            mini.ToggleLyricsFormCommand.Execute(null);
            await Frames(700);
            var dots = win.GetVisualDescendants().OfType<StackPanel>()
                .First(p => p.Classes.Contains("mini-intro-dots") && ReferenceEquals(p.DataContext, vm.LyricLines[0]) && p.IsEffectivelyVisible);
            double Scale() => ((ScaleTransform)dots.RenderTransform!).ScaleX;

            var still = await Scales(dots, 1500);
            Assert.True(still.Max() - still.Min() < 0.001, $"paused: the mini dots kept breathing ({still.Min():F3}..{still.Max():F3})");
            Assert.Equal(1.0, still[^1], 3);

            player.State = PlaybackState.Playing;
            var until = Environment.TickCount64 + 4000;
            while (Scale() > 0.95 && Environment.TickCount64 < until)
                await Frames(15);
            var beforePause = Scale();
            Assert.True(beforePause <= 0.95, $"playing: the mini dots did not breathe in ({beforePause:F3})");

            player.State = PlaybackState.Paused;
            var held = await Scales(dots, 1000);
            Assert.True(Math.Abs(held[0] - beforePause) < 0.015, $"the mini dots jumped on pause: {beforePause:F3} → {held[0]:F3}");
            Assert.True(held.Max() - held.Min() < 0.001, $"paused: the mini dots kept breathing ({held.Min():F3}..{held.Max():F3})");
        }
        finally
        {
            win.Close();
            mini.Dispose();
        }
    }
}
