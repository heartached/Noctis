using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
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

    // ── ReplayGain: the mode the switch brings back after Reset to Defaults ──

    [AvaloniaFact]
    public async Task ResetToDefaults_ThenReplayGainOn_TakesTheFreshInstallMode()
    {
        var (fresh, _) = await CreateLoadedAsync();
        fresh.ReplayGainEnabled = true;
        var freshMode = fresh.ReplayGainMode;

        var (vm, _) = await CreateLoadedAsync();
        vm.ReplayGainMode = "Album";
        vm.ResetSettingsToDefaults(new AppSettings());
        Assert.False(vm.ReplayGainEnabled);

        vm.ReplayGainEnabled = true;
        Assert.Equal(freshMode, vm.ReplayGainMode);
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

/// <summary>12-19 sweep, Audio tab: what follows a language switch.</summary>
[Collection("Localization")]
public class AudioTabLanguage1219Tests
{
    /// <summary>The ReplayGain Mode picker listed "Off", "Track", "Album", "Auto" in English in
    /// every language (a plain string array); its choices are named in the app language now,
    /// and a switch relabels them with the same mode kept.</summary>
    [AvaloniaFact]
    public async Task ReplayGainModePicker_IsInTheAppLanguage_AndKeepsTheModeOnASwitch()
    {
        try
        {
            Loc.Instance.SetCulture("en");
            var vm = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
            await vm.LoadAsync();
            vm.ReplayGainMode = "Album";
            Assert.Equal("Album", vm.SelectedReplayGainModeOption!.Mode);

            vm.LanguageChoice = vm.LanguageOptions.First(o => o.Code == "de");
            Assert.Equal("de", Loc.Instance.Culture.TwoLetterISOLanguageName);
            Assert.Equal(new[] { "Off", "Track", "Album", "Auto" }, vm.ReplayGainModeChoices.Select(o => o.Mode));
            Assert.Equal(Loc.T("Settings.ReplayGainModeTrack"), vm.ReplayGainModeChoices[1].Label);
            Assert.NotEqual("Off", vm.ReplayGainModeChoices[0].Label);
            Assert.Equal("Album", vm.ReplayGainMode);
            Assert.Same(vm.ReplayGainModeChoices[2], vm.SelectedReplayGainModeOption);

            vm.SelectedReplayGainModeOption = vm.ReplayGainModeChoices[1];
            Assert.Equal("Track", vm.ReplayGainMode);
            vm.SelectedReplayGainModeOption = null; // a ComboBox rebuilding its items
            Assert.Equal("Track", vm.ReplayGainMode);
        }
        finally { Loc.Instance.SetCulture("en"); }
    }

    /// <summary>The Crossfade Duration chips read "3s", "6s" in every language beside a
    /// translated "10秒" (only 10s had a string). In Japanese all three are in seconds now, and
    /// the ReplayGain Mode picker on the page shows the picked mode by its Japanese name.</summary>
    [AvaloniaFact]
    public void CrossfadeChips_AndReplayGainMode_OnThePage_AreInTheAppLanguage()
    {
        try
        {
            Loc.Instance.SetCulture("ja");
            AddToPlaylistDialogTests.EnsureAppStyles();
            var vm = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
            vm.SongTransitionsEnabled = true;
            vm.IsCrossfadeStyle = true;
            vm.ReplayGainMode = "Track";
            vm.SelectedSettingsTab = SettingsViewModel.TabAudio;
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 1000, Height = 900, Content = view };
            window.Show();
            try
            {
                for (var i = 0; i < 30; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
                var panel = view.FindControl<StackPanel>("AudioTabPanel")!;
                var chips = panel.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("preset-chip")).ToList();
                Assert.Equal(new[] { "3秒", "6秒", "10秒" }, chips.Select(c => c.Content as string));

                var mode = panel.GetVisualDescendants().OfType<ComboBox>()
                    .Single(c => Avalonia.Automation.AutomationProperties.GetName(c) == Loc.T("Settings.Mode"));
                var picked = Assert.IsType<SettingsViewModel.ReplayGainModeOption>(mode.SelectedItem);
                Assert.Equal("Track", picked.Mode);
                Assert.Equal("トラック", picked.ToString());
            }
            finally { window.Close(); }
        }
        finally { Loc.Instance.SetCulture("en"); }
    }
}
