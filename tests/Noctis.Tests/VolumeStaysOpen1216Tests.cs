using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-15 (1.8.0): "I have like 1 second to adjust the volume, then the slider is like:
/// nope" (Luwi, worst toward the low end) and "the text showing what is playing the sound hides
/// the slider" (Duckyvictus). The volume capsule must stay while the pointer is on it, on the
/// speaker or between them and while the button is held, and nothing may lie over the slider.
/// Owner 12-17: it opens and closes with the pointer (no 1.5 s of lingering), and while it is
/// open no tip shows: not the device's name, nor those of the buttons it lies over.
/// </summary>
public class VolumeStaysOpen1216Tests
{
    private const string Device = "Speakers (Realtek(R) Audio)";

    private static void EnsureIcons()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("SpeakerHighIcon", null, out _)) return;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/"))
        { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
    }

    private sealed record Rig(Window Window, PlaybackBarView Bar, PlayerViewModel Vm, FakeAudioPlayer Audio)
    {
        public Button Button => Bar.FindControl<Button>("VolumeButton")!;
        public Popup Flyout => Bar.FindControl<Popup>("VolumeFlyout")!;
        public Border Capsule => Bar.FindControl<Border>("VolumeCapsule")!;
        public Slider Slider => Bar.FindControl<Slider>("VolumeSlider")!;
        public Rect In(Visual v) => new(v.TranslatePoint(new Point(0, 0), Window)!.Value, v.Bounds.Size);
        public Point Centre(Visual v) => In(v).Center;

        /// <summary>Open and not on its way out.</summary>
        public bool Shown => Flyout.IsOpen && !Bar.IsVolumeFlyoutExiting;

        public void Move(Point p, RawInputModifiers held = RawInputModifiers.None)
        {
            Window.MouseMove(p, held);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static Rig Build(int volume = 62, Action<PlayerViewModel>? configure = null, bool persistentBar = false)
    {
        EnsureIcons();
        var audio = new FakeAudioPlayer { OutputDeviceName = Device };
        var vm = new PlayerViewModel(audio, new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        vm.Volume = volume;
        vm.OutputDeviceName = Device;
        configure?.Invoke(vm);
        var bar = new PlaybackBarView { DataContext = vm };
        if (persistentBar) bar.CompactWhenLyricsPageActive = false;
        var window = new Window { Width = 1400, Height = 400, Content = bar };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return new Rig(window, bar, vm, audio);
    }

    /// <summary>Lets real time pass with the dispatcher (and its timers) running.</summary>
    private static async Task Wait(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>Opens it the way a mouse does: rest on the speaker until the hover-open fires.</summary>
    private static async Task<Rig> HoverOpen(int volume = 62, Action<PlayerViewModel>? configure = null)
    {
        var rig = Build(volume, configure);
        rig.Capsule.Transitions = null; // the open pose at once
        rig.Move(rig.Centre(rig.Button));
        await Wait(400);
        rig.Window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        Assert.True(rig.Shown);
        return rig;
    }

    private static ToolTip OpenTip(Rig rig, Control owner)
    {
        ToolTip.SetIsOpen(owner, true);
        Dispatcher.UIThread.RunJobs();
        rig.Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var tip = rig.Window.GetVisualDescendants().OfType<ToolTip>().FirstOrDefault(t => t.IsEffectivelyVisible);
        Assert.NotNull(tip);
        return tip!;
    }

    // ── The device name ("what is playing the sound") ─────────────────────────────────────

    [AvaloniaFact]
    public async Task WhileItIsOpen_NoTipShows_AndTheButtonsTipsComeBackAfter()
    {
        var rig = Build();
        rig.Capsule.Transitions = null;
        var buttons = rig.Bar.FindControl<StackPanel>("RightButtons")!.Children.OfType<Button>()
            .Where(b => b.IsVisible && ToolTip.GetTip(b) != null).ToList();
        Assert.True(buttons.Count >= 2, "Lyrics and Queue");
        // A tip left up from the way to the speaker.
        OpenTip(rig, buttons[0]);
        rig.Move(rig.Centre(rig.Button));
        await Wait(300);
        Assert.True(rig.Shown);
        Assert.Null(ToolTip.GetTip(rig.Capsule));
        Assert.All(buttons, b =>
        {
            Assert.False(ToolTip.GetIsOpen(b));
            Assert.False(ToolTip.GetServiceEnabled(b));
        });
        Assert.DoesNotContain(rig.Window.GetVisualDescendants().OfType<ToolTip>(), t => t.IsEffectivelyVisible);
        rig.Move(new Point(10, 10));
        await Wait(800);
        Assert.False(rig.Flyout.IsOpen);
        Assert.All(buttons, b => Assert.True(ToolTip.GetServiceEnabled(b)));
        rig.Window.Close();
    }

    [AvaloniaFact]
    public void DeviceTip_OnTheSpeakerButton_LiesAboveIt()
    {
        var rig = Build();
        var tip = OpenTip(rig, rig.Button);
        var tipRect = rig.In(tip);
        Assert.True(tipRect.Bottom <= rig.In(rig.Button).Top, $"tip {tipRect} over the button {rig.In(rig.Button)}");
        ToolTip.SetIsOpen(rig.Button, false);
        rig.Window.Close();
    }

    /// <summary>Always Show Volume Slider: the speaker's tip (with the device) stays clear of the
    /// slider beside it.</summary>
    [AvaloniaFact]
    public async Task DeviceTip_WithTheInlineSlider_LeavesTheSliderClear()
    {
        var rig = Build(configure: vm => vm.IslandInlineVolume = true, persistentBar: true);
        await Wait(500);
        rig.Window.UpdateLayout();
        Assert.Same(rig.Bar.FindControl<Canvas>("InlineVolumeCanvas"), rig.Bar.FindControl<Grid>("VolumePill")!.Parent);
        var tip = OpenTip(rig, rig.Button);
        var tipRect = rig.In(tip);
        var slider = rig.In(rig.Slider);
        Assert.False(tipRect.Intersects(slider), $"tip {tipRect} over the slider {slider}");
        ToolTip.SetIsOpen(rig.Button, false);
        rig.Window.Close();
    }

    // ── Staying open ──────────────────────────────────────────────────────────────────────

    /// <summary>Slowly from the speaker to the bar's left end, one pixel at a time, a few pixels
    /// off the bar's line up and down: never a close.</summary>
    [AvaloniaFact]
    public async Task SlowSweepToTheLowEnd_OffTheLineByAFewPixels_NeverCloses()
    {
        var rig = await HoverOpen();
        var slider = rig.In(rig.Slider);
        var start = rig.Centre(rig.Button);
        for (var x = start.X; x >= slider.Left - 6; x -= 1)
        {
            var dy = ((int)x % 7) - 3; // drifts ±3 px around the bar's line
            rig.Move(new Point(x, slider.Center.Y + dy));
            Assert.False(rig.Bar.IsVolumeFlyoutCloseArmed, $"close armed at x={x}");
        }
        await Wait(2000);
        Assert.True(rig.Shown);
        rig.Window.Close();
    }

    /// <summary>It opens and closes with the pointer: no wait to notice on either side.</summary>
    [AvaloniaFact]
    public async Task ItOpensAndCloses_WithThePointer()
    {
        var rig = Build();
        rig.Capsule.Transitions = null;
        rig.Move(rig.Centre(rig.Button));
        await Wait(120);
        Assert.True(rig.Shown, "not open 120 ms after the pointer came");
        rig.Window.UpdateLayout();
        var capsule = rig.In(rig.Capsule);
        rig.Move(new Point(capsule.Left - 30, capsule.Top - 40));
        await Wait(120);
        Assert.False(rig.Shown, "still open 120 ms after the pointer left");
        // Back on the speaker while it goes: it turns around.
        rig.Move(rig.Centre(rig.Button));
        await Wait(120);
        Assert.True(rig.Shown);
        rig.Window.Close();
    }

    /// <summary>Crossing between the bar and the speaker (the capsule's hit area, then the real
    /// button under the glyph) in both directions arms no close.</summary>
    [AvaloniaFact]
    public async Task CrossingBetweenTheBarAndTheSpeaker_ArmsNoClose()
    {
        var rig = await HoverOpen();
        var button = rig.In(rig.Button);
        var y = button.Center.Y;
        for (var round = 0; round < 3; round++)
        {
            for (var x = button.Right - 3; x >= rig.In(rig.Slider).Right - 10; x -= 1)
            {
                rig.Move(new Point(x, y));
                Assert.False(rig.Bar.IsVolumeFlyoutCloseArmed, $"close armed at x={x} (left)");
            }
            for (var x = rig.In(rig.Slider).Right - 10; x <= button.Right - 3; x += 1)
            {
                rig.Move(new Point(x, y));
                Assert.False(rig.Bar.IsVolumeFlyoutCloseArmed, $"close armed at x={x} (right)");
            }
        }
        rig.Window.Close();
    }

    /// <summary>Resting on the speaker without moving: it stays (the button's own tip stays off).</summary>
    [AvaloniaFact]
    public async Task RestingStillOnTheSpeaker_StaysOpen()
    {
        var rig = await HoverOpen();
        await Wait(3000);
        Assert.True(rig.Shown);
        Assert.False(ToolTip.GetServiceEnabled(rig.Button));
        rig.Window.Close();
    }

    /// <summary>A held button keeps it open wherever the pointer goes, beyond either end and off
    /// the island; after the release away from it, it closes.</summary>
    [AvaloniaFact]
    public async Task HeldButton_KeepsItOpen_BeyondTheEnds_ThenClosesAfterTheRelease()
    {
        var rig = await HoverOpen(volume: 50);
        var slider = rig.In(rig.Slider);
        rig.Window.MouseDown(slider.Center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        var far = new Point(slider.Left - 120, slider.Top - 80);
        for (var x = slider.Center.X; x >= far.X; x -= 4)
            rig.Move(new Point(x, slider.Center.Y - (slider.Center.X - x) / 2), RawInputModifiers.LeftMouseButton);
        Assert.Equal(0, rig.Vm.Volume);
        await Wait(2500);
        Assert.True(rig.Shown, "closed while the button was held");
        rig.Move(new Point(slider.Right + 400, slider.Center.Y), RawInputModifiers.LeftMouseButton);
        Assert.Equal(100, rig.Vm.Volume);
        await Wait(500);
        Assert.True(rig.Shown);
        rig.Window.MouseUp(new Point(slider.Right + 400, slider.Center.Y), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        await Wait(800);
        Assert.False(rig.Flyout.IsOpen);
        rig.Window.Close();
    }

    /// <summary>A keyboard change keeps it a moment after the LAST change, even when a hover
    /// close was already counting down.</summary>
    [AvaloniaFact]
    public async Task KeyboardChange_RestartsTheMoment_AfterTheLastChange()
    {
        var rig = Build(volume: 50);
        rig.Capsule.Transitions = null;
        rig.Move(rig.Centre(rig.Button));
        rig.Button.Focus(NavigationMethod.Pointer);
        rig.Button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.True(rig.Shown);
        // The pointer goes away: the hover close counts down.
        rig.Move(new Point(10, 10));
        Assert.True(rig.Bar.IsVolumeFlyoutCloseArmed);
        await Wait(900);
        // Keys on the still-focused speaker: it stays while they come and after them.
        for (var i = 0; i < 3; i++)
        {
            rig.Button.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down });
            await Wait(600);
            Assert.True(rig.Shown, $"closed {i} after a key");
        }
        Assert.Equal(35, rig.Vm.Volume);
        rig.Window.Close();
    }

    /// <summary>The wheel on the speaker: stays while the pointer is there.</summary>
    [AvaloniaFact]
    public async Task WheelOnTheSpeaker_StaysOpenWhileThePointerIsThere()
    {
        var rig = Build(volume: 50);
        rig.Capsule.Transitions = null;
        var at = rig.Centre(rig.Button);
        rig.Move(at);
        rig.Window.MouseWheel(at, new Vector(0, -1));
        Dispatcher.UIThread.RunJobs();
        Assert.True(rig.Shown);
        await Wait(2000);
        Assert.True(rig.Shown);
        Assert.Equal(45, rig.Vm.Volume);
        rig.Window.Close();
    }
}
