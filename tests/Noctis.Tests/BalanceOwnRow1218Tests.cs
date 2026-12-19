using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-18: Balance sat in Mono Audio's row with no line between, so it read as a part of
/// it. It is not (ChannelMixProvider applies the balance gains to stereo too), so it gets its
/// own row, a hairline above it like any other setting, and stays shown with Mono Audio off.
/// </summary>
public class BalanceOwnRow1218Tests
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

    [AvaloniaFact]
    public void Balance_IsItsOwnRow_AndStaysShownWithMonoAudioOff()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return; // no channel mix rows there
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
        vm.MonoAudio = false;
        vm.ShowSettingsTab(SettingsViewModel.TabAudio, SettingsViewModel.SubAudioOutput);
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 900, Content = view };
        window.Show();
        try
        {
            Pump();
            var monoRow = view.FindControl<Border>("MonoAudioRow")!;
            var balanceRow = view.FindControl<Border>("BalanceRow")!;
            var mono = view.GetVisualDescendants().OfType<LottieToggle>().Single(t => AutomationProperties.GetName(t) == Loc.T("Settings.MonoAudio"));
            var slider = view.FindControl<SmoothSlider>("AudioBalanceSlider")!;

            // Two setting rows side by side in the same card; each holds only its own setting.
            Assert.Contains("setting-row", monoRow.Classes);
            Assert.Contains("setting-row", balanceRow.Classes);
            var parent = (Panel)monoRow.GetLogicalParent()!;
            Assert.Same(parent, balanceRow.GetLogicalParent());
            Assert.Equal(parent.Children.IndexOf(monoRow) + 1, parent.Children.IndexOf(balanceRow));
            Assert.Same(monoRow, mono.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row")));
            Assert.Same(balanceRow, slider.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row")));

            // A hairline above Balance, the same paddings as its neighbours.
            Assert.Equal(1, balanceRow.BorderThickness.Top);
            Assert.Equal(monoRow.Padding, balanceRow.Padding);
            // The next row (layout B, 12-19: past the SURROUND heading that follows Balance on Windows).
            var next = parent.Children.Skip(parent.Children.IndexOf(balanceRow) + 1).OfType<Border>().First(b => b.Classes.Contains("setting-row"));
            Assert.Equal(next.Padding, balanceRow.Padding);
            Assert.True(balanceRow.Bounds.Top >= monoRow.Bounds.Bottom - 0.5);

            // Mono Audio off: Balance is still there and usable; switching mono on or off never moves it away.
            Assert.False(vm.MonoAudio);
            Assert.True(slider.IsEffectivelyVisible && slider.IsEffectivelyEnabled);
            vm.MonoAudio = true;
            Pump();
            Assert.True(slider.IsEffectivelyVisible && slider.IsEffectivelyEnabled);
            vm.MonoAudio = false;
            Pump();
            Assert.True(slider.IsEffectivelyVisible && slider.IsEffectivelyEnabled);

            // Settings search still finds both.
            var box = view.FindControl<TextBox>("SettingsSearchBox")!;
            foreach (var (query, control) in new (string, Control)[] { (Loc.T("Settings.MonoAudio"), mono), (Loc.T("Settings.Balance"), slider) })
            {
                box.Text = query;
                Pump(4);
                Assert.Contains(view.SearchIndexForTests!.Query(query), e => e.Card.GetLogicalDescendants().Contains(control));
            }
            box.Text = "";
        }
        finally { window.Close(); }
    }
}
