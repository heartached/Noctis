using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The volume capsule (owner 12-07: "attached, and it comes from the volume icon", as the
/// reference web player's): one capsule that holds the slider and the speaker. It is anchored on
/// the speaker button, its right end stays around the speaker and its left end slides out over
/// the other buttons; closed it is the button's own box. The speaker under it stays the real
/// button. (This replaces the 10-08 pill that floated beside the button with a drop shadow.)
/// </summary>
public class VolumeCapsuleTests
{
    private static void EnsureIcons()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("SpeakerHighIcon", null, out _)) return;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/"))
        { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
    }

    private sealed record Rig(Window Window, PlaybackBarView Bar, PlayerViewModel Vm)
    {
        public Button Button => Bar.FindControl<Button>("VolumeButton")!;
        public Popup Flyout => Bar.FindControl<Popup>("VolumeFlyout")!;
        public Panel Root => Bar.FindControl<Panel>("VolumeFlyoutRoot")!;
        public Border Capsule => Bar.FindControl<Border>("VolumeCapsule")!;
        public GlassPanel Fill => Bar.FindControl<GlassPanel>("VolumeFlyoutContent")!;
        public Slider Slider => Bar.FindControl<Slider>("VolumeSlider")!;

        public Rect In(Visual v) => new(v.TranslatePoint(new Point(0, 0), Window)!.Value, v.Bounds.Size);
    }

    /// <summary>Opens the capsule with the pointer on the speaker. <paramref name="settled"/>
    /// drops the width transition first, so the open pose is laid out at once.</summary>
    private static Rig Open(int volume = 62, bool settled = true, Action<PlayerViewModel>? configure = null)
    {
        EnsureIcons();
        var vm = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        vm.Volume = volume;
        configure?.Invoke(vm);
        var bar = new PlaybackBarView { DataContext = vm };
        var window = new Window { Width = 900, Height = 300, Content = bar };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var rig = new Rig(window, bar, vm);
        if (settled) rig.Capsule.Transitions = null;
        // Pointer over the speaker button so the posted hover check never arms the close.
        var at = rig.Button.TranslatePoint(new Point(rig.Button.Bounds.Width / 2, rig.Button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(at);
        Dispatcher.UIThread.RunJobs();
        rig.Button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        // Hit testing reads the composed scene: commit the open pose to it.
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        Assert.True(rig.Flyout.IsOpen);
        return rig;
    }

    [AvaloniaFact]
    public void Capsule_HoldsTheSliderAndTheSpeaker_OnTheIslandsLine()
    {
        var rig = Open();
        var button = rig.In(rig.Button);
        var capsule = rig.In(rig.Capsule);

        // Its right end is the speaker button's, and it is the button's height on its line.
        Assert.Equal(button.Right, capsule.Right, 1);
        Assert.Equal(button.Top, capsule.Top, 1);
        Assert.Equal(button.Height, capsule.Height, 1);
        // The speaker is inside it, and the slider sits to the speaker's left, inside it too.
        Assert.True(capsule.Contains(button.Inflate(-1)), $"capsule {capsule} does not hold the button {button}");
        var slider = rig.In(rig.Slider);
        Assert.True(slider.Right <= button.Left && slider.Left >= capsule.Left + 8 && slider.Top >= capsule.Top && slider.Bottom <= capsule.Bottom,
            $"slider {slider} in capsule {capsule}, button {button}");
        // The fill is the capsule's own size and a full capsule shape; nothing draws a ring or a shadow.
        Assert.Equal(capsule.Size, rig.In(rig.Fill).Size);
        Assert.Equal(new CornerRadius(999), rig.Fill.CornerRadius);
        Assert.Equal(0, rig.Fill.BoxShadow.Count);
        // Owner 12-10: no outline, just like the player bar (GlassPanel's default edge is a white line
        // drawn with Liquid Glass or Reduce Glass on).
        Assert.Equal(0, rig.Fill.EdgeThickness);
        Assert.Equal(rig.Bar.FindControl<GlassPanel>("IslandGlass")!.EdgeThickness, rig.Fill.EdgeThickness);

        // All of it inside the island.
        var island = rig.In(rig.Bar.FindControl<Border>("IslandBorder")!);
        Assert.True(island.Contains(capsule), $"capsule {capsule} outside the island {island}");
        // Three buttons beside the speaker (the stock bar): room for the full capsule and bar.
        Assert.Equal(136, capsule.Width, 1);
        Assert.Equal(84, rig.Slider.Bounds.Width, 1);
        rig.Window.Close();
    }

    /// <summary>Owner 12-07: with two buttons beside the speaker the capsule lay over the track
    /// box's end, cutting its title and seek line. It now stops short of the box, with a shorter
    /// bar, and the box keeps its bars and dots.</summary>
    [AvaloniaFact]
    public void Capsule_StopsShortOfTheTrackBox_WithAShorterBar_WhenFewButtonsAreBesideIt()
    {
        var rig = Open(configure: vm => vm.IslandShowMiniPlayer = false);
        Assert.True(rig.Bar.FindControl<Grid>("TrackInfoPanel")!.IsVisible);
        var box = rig.In(rig.Bar.FindControl<Border>("TrackInfoBox")!);
        var capsule = rig.In(rig.Capsule);
        var button = rig.In(rig.Button);

        Assert.True(capsule.Left >= box.Right + 3, $"capsule {capsule} over the track box {box}");
        Assert.Equal(button.Right, capsule.Right, 1);
        Assert.InRange(rig.Slider.Bounds.Width, 48, 83);
        // The bar still fills the capsule: 14 before it, 4 between it and the speaker's box.
        var slider = rig.In(rig.Slider);
        Assert.Equal(capsule.Left + 14, slider.Left, 1);
        Assert.Equal(button.Left - 4, slider.Right, 1);
        var trailing = rig.Bar.FindControl<StackPanel>("TrackBoxTrailing")!;
        Assert.Equal(1, trailing.Opacity);
        Assert.True(trailing.IsHitTestVisible);

        // The level still reads across the whole (shorter) bar.
        var fill = rig.Bar.FindControl<Border>("VolumeTrackFill")!;
        Assert.Equal(rig.Slider.Bounds.Width * 0.62, fill.Width, 2);
        rig.Window.Close();
    }

    [AvaloniaFact]
    public void Capsule_GrowsOutOfTheSpeaker_AndGoesBackIntoIt()
    {
        var rig = Open(settled: false);
        // Open: the target is the whole pop-up's width; the pop-up itself never resizes (its
        // right edge is the anchor), only the capsule in it does, from its right end.
        Assert.Equal(rig.Root.Width, rig.Capsule.GetBaseValue(Layoutable.WidthProperty).GetValueOrDefault());
        Assert.Equal(HorizontalAlignment.Right, rig.Capsule.HorizontalAlignment);
        Assert.True(rig.Capsule.ClipToBounds);
        Assert.Contains(rig.Capsule.Transitions!.OfType<Avalonia.Animation.TransitionBase>(), t => t.Property == Layoutable.WidthProperty);
        Assert.Equal(rig.In(rig.Button).Right, rig.In(rig.Root).Right, 1);

        // Closed: the speaker button's own box.
        rig.Button.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Escape });
        Assert.Equal(rig.Button.Bounds.Width, rig.Capsule.GetBaseValue(Layoutable.WidthProperty).GetValueOrDefault());
        Assert.Equal(0, rig.Fill.GetBaseValue(GlassPanel.FadeProperty).GetValueOrDefault());
        rig.Window.Close();
    }

    /// <summary>The capsule lies over the speaker button, but its fill and the glyph it draws
    /// there take no clicks: the click that mutes, hover and the keyboard stay the button's.</summary>
    [AvaloniaFact]
    public void SpeakerUnderTheCapsule_StaysTheRealButton()
    {
        var rig = Open();
        var button = rig.Button;
        foreach (var local in new[]
                 {
                     new Point(button.Bounds.Width / 2, button.Bounds.Height / 2),
                     new Point(3, button.Bounds.Height / 2),
                     new Point(button.Bounds.Width / 2, 3),
                 })
        {
            var at = button.TranslatePoint(local, rig.Window)!.Value;
            var hit = rig.Window.InputHitTest(at) as Visual;
            Assert.NotNull(hit);
            Assert.True(ReferenceEquals(hit, button) || hit!.GetVisualAncestors().Contains(button),
                $"at {local}: hit {hit!.GetType().Name}#{(hit as Control)?.Name}, not the speaker button");
        }
        Assert.False(rig.Fill.IsHitTestVisible);
        Assert.False(rig.Bar.FindControl<Panel>("VolumeCapsuleGlyph")!.IsHitTestVisible);

        // Left of the speaker the capsule takes the pointer everywhere, its padding too.
        var capsule = rig.In(rig.Capsule);
        // (Points inside its round left end: the padding beside the slider, the strip above it.)
        foreach (var at in new[] { new Point(capsule.Left + 6, capsule.Center.Y), new Point(capsule.Left + 40, capsule.Top + 1.5) })
        {
            var pad = rig.Window.InputHitTest(at) as Visual;
            Assert.True(pad != null && (ReferenceEquals(pad, rig.Capsule) || pad.GetVisualAncestors().Contains(rig.Capsule)),
                $"the capsule lets the pointer through at {at} (capsule {capsule}): hit {pad?.GetType().Name}#{(pad as Control)?.Name} < {string.Join(" < ", (pad?.GetVisualAncestors() ?? Enumerable.Empty<Visual>()).Take(5).Select(v => v.GetType().Name + "#" + (v as Control)?.Name + v.Bounds))}");
        }
        rig.Window.Close();
    }

    /// <summary>The glyph drawn over the fill is the button's own: same picture, same place.</summary>
    [AvaloniaFact]
    public void GlyphOnTheCapsule_MatchesTheButtons()
    {
        var rig = Open(volume: 80);
        var glyph = rig.Bar.FindControl<Panel>("VolumeCapsuleGlyph")!;
        Viewbox Shown(Visual root) => root.GetVisualDescendants().OfType<Viewbox>().Single(v => v.IsVisible);
        Geometry Data(Viewbox v) => v.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single().Data!;

        foreach (var muted in new[] { false, true })
        {
            rig.Vm.IsMuted = muted;
            Dispatcher.UIThread.RunJobs();
            rig.Window.UpdateLayout();
            var mine = Shown(glyph);
            var theirs = Shown(rig.Button);
            Assert.Same(Data(theirs), Data(mine));
            Assert.Equal(theirs.Opacity, mine.Opacity);
            var a = rig.In(mine);
            var b = rig.In(theirs);
            Assert.True(Math.Abs(a.X - b.X) < 0.01 && Math.Abs(a.Y - b.Y) < 0.01 && a.Size == b.Size, $"glyph {a} vs the button's {b}");
        }
        rig.Window.Close();
    }

    private static double Luma(Color c) => (c.R + c.G + c.B) / 3.0;

    /// <summary>The capsule is part of the bar: with Liquid Glass off its fill is opaque (it
    /// covers the buttons and the track box's end it lies over) and it is the island's own look
    /// over the page, a touch lighter, not the theme's near-black island brush.</summary>
    [AvaloniaFact]
    public void Fill_IsOpaque_AndTakesTheIslandsLookOverThePage()
    {
        var app = Application.Current!;
        if (!app.Resources.TryGetResource("HeartFillIcon", null, out _))
        {
            app.Resources["InterSemiBold"] = FontFamily.Default;
            app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
        }
        var rig = Open();
        var page = Color.Parse("#222222");
        rig.Vm.IslandBackgroundOpacity = 0.16;
        rig.Bar.BackdropColor = page;
        Dispatcher.UIThread.RunJobs();

        var fill = Assert.IsAssignableFrom<ISolidColorBrush>(rig.Fill.Background);
        Assert.Equal(255, fill.Color.A);
        Assert.Equal(1, fill.Opacity);
        // A shade lighter than the page it floats over, and nowhere near the old #181818 pill.
        Assert.InRange(Luma(fill.Color) - Luma(page), 3, 40);

        // A light page under the translucent island: the capsule goes light with it.
        rig.Bar.BackdropColor = Colors.White;
        Dispatcher.UIThread.RunJobs();
        fill = Assert.IsAssignableFrom<ISolidColorBrush>(rig.Fill.Background);
        Assert.Equal(255, fill.Color.A);
        Assert.True(Luma(fill.Color) > 180, $"capsule {fill.Color} on a white page");
        rig.Window.Close();
    }
}
