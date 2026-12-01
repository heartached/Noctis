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
}
