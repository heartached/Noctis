using Avalonia.Controls;
using ShapePath = Avalonia.Controls.Shapes.Path;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-12: Convert and Scan ReplayGain have one action button that shows what the run is
/// doing (the check; a ring round a stop square while it runs; the check drawing back in when it
/// completes) instead of a separate Stop and a status line at the bottom. Their rows carry the
/// "E" badge, no "Pending" chip, and a finished file reads "Completed" without colour.
/// </summary>
public class RunButton1212Tests
{
    private static void Pump(int n = 10)
    {
        for (var i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
    }

    [AvaloniaFact]
    public void ThePressStarts_TheSameDiscStops_AndCompletingDrawsTheCheckIn()
    {
        int started = 0, stopped = 0;
        var canStart = true;
        var start = new RelayCommand(() => started++, () => canStart);
        var stop = new RelayCommand(() => stopped++);
        var button = new RunButton { StartCommand = start, StopCommand = stop, StartTip = "Convert", StopTip = "Stop" };
        var win = new Window { Content = button, Width = 200, Height = 200 };
        win.Show();
        try
        {
            Pump();
            var check = button.FindControl<ShapePath>("CheckGlyph")!;
            var square = button.FindControl<ShapePath>("StopGlyph")!;
            var ring = button.FindControl<Noctis.Controls.LoadingSpinner>("Ring")!;

            // Ready: the check, enabled while the command can run.
            Assert.DoesNotContain("away", check.Classes);
            Assert.Contains("away", square.Classes);
            Assert.False(ring.IsActive);
            Assert.Equal("Convert", ToolTip.GetTip(button.Button));
            canStart = false;
            start.NotifyCanExecuteChanged();
            Assert.False(button.Button.IsEnabled);
            canStart = true;
            start.NotifyCanExecuteChanged();
            Assert.True(button.Button.IsEnabled);

            button.Button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, started);

            // Running: the ring turns round the stop square; the same press stops.
            button.IsRunning = true;
            Assert.Contains("away", check.Classes);
            Assert.DoesNotContain("away", square.Classes);
            Assert.DoesNotContain("away", ring.Classes);
            Assert.True(ring.IsActive);
            Assert.Equal("Stop", ToolTip.GetTip(button.Button));
            Assert.True(button.Button.IsEnabled);
            button.Button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, stopped);
            Assert.Equal(1, started);

            // Completed: the check comes back and draws itself in (hidden offset, then 0).
            button.IsCompleted = true;
            Assert.Equal(RunButton.CheckHiddenOffset, check.StrokeDashOffset);
            button.IsRunning = false;
            Assert.DoesNotContain("away", check.Classes);
            Assert.False(ring.IsActive);
            // The headless clock runs the transition most of the way, not reliably to its last
            // frame: well past the point where the whole check shows is the proof it draws.
            for (var i = 0; i < 100 && check.StrokeDashOffset > 1; i++) Pump(2);
            Assert.True(check.StrokeDashOffset < 1, $"the check stopped at offset {check.StrokeDashOffset}");
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void ConvertRows_CarryTheExplicitBadge_NoPendingChip_AndACompletedChipWithoutColour()
    {
        var row = new AudioConverterViewModel.JobRow { Track = new Track { Title = "Janice STFU", Artist = "Drake", IsExplicit = true } };
        Assert.True(row.IsExplicit);
        Assert.Equal(AudioConverterViewModel.JobState.Pending, row.State);
        Assert.False(row.ShowChip);
        row.State = AudioConverterViewModel.JobState.Done;
        Assert.True(row.ShowChip);
        Assert.Equal("Completed", row.ChipText);
        Assert.Equal("Completed", Loc.T("AudioConverter.StateDone"));

        var axaml = File.ReadAllText(FindRepoFile("src/Noctis/Views/AudioConverterDialog.axaml"));
        Assert.DoesNotContain("cv-chip.done", axaml);
        Assert.DoesNotContain("cv-chip.skipped", axaml);
        Assert.Contains("IsVisible=\"{Binding IsExplicit}\"", axaml);
        var rg = File.ReadAllText(FindRepoFile("src/Noctis/Views/ReplayGainScannerDialog.axaml"));
        Assert.DoesNotContain("rg-chip.done", rg);
        Assert.DoesNotContain("rg-chip.tagged", rg);
        Assert.Contains("IsVisible=\"{Binding IsExplicit}\"", rg);

        var rgRow = new ReplayGainScannerViewModel.RgJobRow { Track = new Track { Title = "a", IsExplicit = true } };
        Assert.True(rgRow.IsExplicit);
        Assert.False(rgRow.ShowChip);
    }

    private static string FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = System.IO.Path.Combine(dir.FullName, relative);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(relative);
    }
}
