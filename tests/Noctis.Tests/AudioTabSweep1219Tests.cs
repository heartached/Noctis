using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 Settings sweep, Audio tab: bugs found row by row, each proven here first.
/// </summary>
public class AudioTabSweep1219Tests
{
    private static void Pump(int frames = 20)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<(SettingsViewModel Vm, FakeAudioPlayer Audio)> CreateLoadedAsync()
    {
        var vm = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        var audio = new FakeAudioPlayer();
        vm.SetAudioPlayer(audio);
        return (vm, audio);
    }

    private static void EnsureLibVlc()
    {
        if (OperatingSystem.IsMacOS())
        {
            var dir = VlcAudioPlayer.PickMacLibVlcDirectory(AppContext.BaseDirectory, File.Exists);
            Assert.SkipWhen(dir is null, "no libvlc on this Mac (install VLC.app or Homebrew's libvlc)");
            LibVLCSharp.Shared.Core.Initialize(dir);
            return;
        }
        LibVLCSharp.Shared.Core.Initialize();
    }

    // ── Equalizer: picking "Custom" in the preset drop-down ──

    /// <summary>
    /// "Custom" is the first entry of the preset drop-down. Picked over a built-in it plays the
    /// built-in's bands on the Custom path (VLC unity make-up + the user pre-amp) instead of at
    /// the built-in's own VLC pre-amp: the level jumped by (unity - P), +7 dB for Rock, the jump
    /// a band edit, Delete and Save already avoid (FoldBuiltInPreampIntoUserPreamp).
    /// </summary>
    [AvaloniaFact]
    public async Task PickingCustomInTheDropDown_OverABuiltIn_KeepsTheLevel()
    {
        EnsureLibVlc();
        var (vm, audio) = await CreateLoadedAsync();
        vm.SelectedEqPresetName = "Rock";
        var before = audio.LastEqualizer!.Value.PreampDb;
        Assert.True(Math.Abs(before - ParametricEqMath.VlcEqUnityPreampDb) > 0.5f, $"Rock preamp {before}");

        vm.SelectedEqPresetName = "Custom";

        Assert.Equal(0, vm.SelectedEqPresetIndex);
        Assert.True(Math.Abs(before - audio.LastEqualizer!.Value.PreampDb) < 0.01f,
            $"applied preamp moved: {before} -> {audio.LastEqualizer!.Value.PreampDb}");
    }

    // ── Layout: a narrow Settings pane, at 100% and 125% ──

    [AvaloniaTheory]
    [InlineData(732, 1.0)]
    [InlineData(732, 1.25)]
    public void AudioTab_NarrowPane_NothingSticksOutOfItsCard(double width, double scaling)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
        vm.SongTransitionsEnabled = true;
        vm.SkipSilenceEnabled = true;
        vm.ReplayGainEnabled = true;
        vm.BpmKeyAnalysisEnabled = true;
        vm.SelectedSettingsTab = SettingsViewModel.TabAudio;
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = width, Height = 900, Content = view };
        if (Math.Abs(scaling - 1) > 1e-9) window.SetRenderScaling(scaling);
        window.Show();
        try
        {
            Pump(40);
            var panel = view.FindControl<StackPanel>("AudioTabPanel")!;
            Assert.True(panel.IsEffectivelyVisible);
            var offenders = new List<string>();
            foreach (var card in panel.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("setting-card") && b.IsEffectivelyVisible))
            {
                var cardRect = new Rect(card.Bounds.Size);
                foreach (var c in card.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0 && !c.GetVisualAncestors().OfType<Viewbox>().Any()))
                {
                    var origin = c.TranslatePoint(default, card);
                    if (origin is null) continue;
                    var r = new Rect(origin.Value, c.Bounds.Size);
                    if (r.Right > cardRect.Right + 0.5 || r.X < -0.5)
                        offenders.Add($"{c.GetType().Name} '{c.Name}' {(c as TextBlock)?.Text} x={r.X:0.#} right={r.Right:0.#} card={cardRect.Right:0.#}");
                    if (c is TextBlock { Text.Length: > 10 } t && t.Bounds.Width < 60)
                        offenders.Add($"squeezed TextBlock '{t.Text}' w={t.Bounds.Width:0.#}");
                }
            }
            Assert.True(offenders.Count == 0, string.Join("\n", offenders.Distinct().Take(40)));
        }
        finally { window.Close(); }
    }
}
