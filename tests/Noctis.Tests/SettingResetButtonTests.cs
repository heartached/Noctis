using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #300: the per-setting Reset pill beside a Settings slider. Its default is written in
/// the XAML, so the first test holds every one of them against what a fresh install really has
/// (the pull request shipped Minimum Line Opacity with 0 where the default is 15). The pill also
/// gives its slider the double-click reset: the Kawarp sliders had none, which is why
/// "double-click the knob" did nothing there (Discord, 12-11).
/// </summary>
public class SettingResetButtonTests
{
    private readonly ITestOutputHelper _o;
    public SettingResetButtonTests(ITestOutputHelper o) => _o = o;

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Noctis.Models.Track track) { }
        public void RecordSkip(Noctis.Models.Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static void DoubleTap(Control target, Visual root)
    {
        var pointer = new Pointer(1, PointerType.Mouse, true);
        var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), root) ?? default;
        var press = new PointerPressedEventArgs(
            target, pointer, root, point, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None, 2);
        target.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, press));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The app's icons and styles: a page whose template reads an icon resource
    /// (Shortcuts) cannot be built without them.</summary>
    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static string BoundSetting(SettingResetButton b) =>
        (b.Parent as Panel)?.Children.OfType<Slider>().FirstOrDefault() is { } s
            ? Avalonia.Automation.AutomationProperties.GetName(s) ?? "?" : "?";

    private async Task WithSettingsAsync(string tab, Func<SettingsViewModel, SettingsView, Window, Task> body)
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        Window? window = null;
        try
        {
            EnsureAppStyles();
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            vm.SelectedSettingsTab = tab;
            var view = new SettingsView { DataContext = vm };
            window = new Window { Width = 1000, Height = 720, Content = view };
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await body(vm, view, window);
        }
        finally
        {
            window?.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public Task AtFactorySettings_NoResetPillShows_AndEachOneWritesItsDefaultBack() =>
        WithSettingsAsync(SettingsViewModel.TabGeneral, (vm, view, window) =>
        {
            // A page's controls exist only while its tab is open, so each tab is checked in turn.
            // (An opened page stays in the tree, so a pill is taken once, the first time it is met.)
            var done = new HashSet<SettingResetButton>();
            foreach (var tab in vm.Sections.Select(s => s.Key).ToList())
            {
                vm.SelectedSettingsTab = tab;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var pills = view.GetLogicalDescendants().OfType<SettingResetButton>().Where(done.Add).ToList();

                foreach (var pill in pills)
                {
                    var name = $"{tab} > {BoundSetting(pill)}";
                    _o.WriteLine($"{name}: value={pill.Value} default={pill.DefaultValue}");
                    // A fresh install: the value IS the default, so the pill is hidden and dead.
                    Assert.False(pill.IsCustom, $"{name}: fresh value {pill.Value} is not the pill's default {pill.DefaultValue}");
                    Assert.Equal(0, pill.Opacity);
                    Assert.False(pill.IsEnabled);
                    Assert.Equal(Loc("Settings.ResetToDefault"), Avalonia.Automation.AutomationProperties.GetName(pill));

                    var slider = (pill.Parent as Panel)!.Children.OfType<Slider>().First();
                    // The user's own value: off the default, inside the slider's range.
                    var own = pill.DefaultValue + 1 <= slider.Maximum ? pill.DefaultValue + 1 : pill.DefaultValue - 0.2;
                    pill.Value = own;
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(pill.IsCustom, $"{name}: {own} still reads as the default");
                    Assert.True(pill.IsEnabled); // it fades in (180 ms), so the opacity is on its way to 1

                    pill.Reset();
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(pill.IsCustom, $"{name}: reset left {pill.Value}, default {pill.DefaultValue}");
                }
            }
            _o.WriteLine($"{done.Count} reset pills");
            Assert.Equal(17, done.Count);

            // The settings behind them are back at what a fresh install has.
            var fresh = new AppSettings();
            Assert.Equal(fresh.LyricsMinLineOpacity, vm.LyricsMinLineOpacity);
            Assert.Equal(fresh.LyricsKawarpWarp, vm.LyricsKawarpWarp, 3);
            Assert.Equal(fresh.LyricsKawarpBlur, vm.LyricsKawarpBlur);
            Assert.Equal(fresh.CrossfadeDuration, vm.CrossfadeDuration, 3);
            Assert.Equal(fresh.PlaybackBarBackgroundOpacity, vm.PlaybackBarBackgroundOpacity, 3);
            Assert.Equal(fresh.AudioBalance, vm.AudioBalance);
            return Task.CompletedTask;
        });

    private static string Loc(string key) => Noctis.Localization.Loc.T(key);

    /// <summary>The Kawarp knobs had no double-click reset; the pill beside each one adds it.</summary>
    [AvaloniaFact]
    public Task DoubleClickOnTheKnob_ResetsASliderThatHadNoHandler_ButNotOnTheLine() =>
        WithSettingsAsync(SettingsViewModel.TabLyrics, (vm, view, window) =>
        {
            var fresh = new AppSettings();
            // The Kawarp knobs only unfold while a Kawarp background is chosen.
            vm.LyricsFlowingLightEnabled = true;
            vm.LyricsFlowingStyle = FlowingStyles.Kawarp;
            Assert.True(vm.IsKawarpStyle);
            var slider = view.GetLogicalDescendants().OfType<Slider>()
                .Single(s => Avalonia.Automation.AutomationProperties.GetName(s) == Loc("Settings.KawarpWarp"));
            for (var i = 0; i < 40 && !slider.GetVisualDescendants().OfType<Thumb>().Any(); i++)
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }
            var thumb = slider.GetVisualDescendants().OfType<Thumb>().First();

            vm.LyricsKawarpWarp = 2.4;
            Dispatcher.UIThread.RunJobs();

            // On the line, away from the knob: nothing.
            DoubleTap(slider, window);
            Assert.Equal(2.4, vm.LyricsKawarpWarp, 3);

            // On the knob: back to the default.
            DoubleTap(thumb, window);
            Assert.Equal(fresh.LyricsKawarpWarp, vm.LyricsKawarpWarp, 3);
            return Task.CompletedTask;
        });

    [AvaloniaFact]
    public void ThePillAlone_ShowsOnlyOffTheDefault_AndAClickWritesItBack()
    {
        var pill = new SettingResetButton { DefaultValue = 6, Tolerance = 0.5, Value = 6.4 };
        Assert.False(pill.IsCustom);
        Assert.Equal(0, pill.Opacity);
        Assert.False(pill.IsEnabled);

        pill.Value = 9;
        Assert.True(pill.IsCustom);
        Assert.Equal(1, pill.Opacity);
        Assert.True(pill.IsEnabled);

        pill.Reset();
        Assert.Equal(6, pill.Value);
        Assert.False(pill.IsEnabled);
    }
}
