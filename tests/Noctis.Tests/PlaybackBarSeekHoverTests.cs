using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-07: the island's timeline and volume as the reference web player has them, and no
/// ring around the bar on the dark themes. Hovering (or dragging) the seek line grows it into a
/// 7px bar with its own round ends, blurs and fades the art / title / artist behind it and shows
/// the elapsed and remaining times. Resting the pointer on the speaker opens the volume pill, to
/// the speaker's left over the other buttons, which fade out under it.
/// </summary>
public class PlaybackBarSeekHoverTests
{
    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static (Window win, PlaybackBarView bar, PlayerViewModel player) Show()
    {
        EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        player.CurrentTrack = new Noctis.Models.Track
        {
            Id = Guid.NewGuid(), Title = "A Song With A Title", Artist = "Artist", Album = "Album",
            FilePath = TestPaths.Primary("Music", "Album", "01.mp3"), Duration = TimeSpan.FromMinutes(3),
        };
        var bar = new PlaybackBarView { DataContext = player, CompactWhenLyricsPageActive = false };
        var win = new Window { Width = 1200, Height = 200, Content = bar };
        win.Show();
        bar.FindControl<Grid>("TrackInfoPanel")!.IsVisible = true;
        Dispatcher.UIThread.RunJobs();
        win.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        return (win, bar, player);
    }

    /// <summary>Lets real time pass until <paramref name="done"/> or the limit. Awaited, so the
    /// test thread goes back to the dispatcher loop: a DispatcherTimer does not tick under a
    /// blocking RunJobs + Sleep pump.</summary>
    private static async Task<bool> WaitFor(Func<bool> done, int limitMs = 1500)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < limitMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return true;
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        return done();
    }

    /// <summary>A point on the seek hit strip, <paramref name="fraction"/> along the seek row.</summary>
    private static Point OnSeekStrip(Window win, PlaybackBarView bar, double fraction = 0.5)
    {
        var row = bar.FindControl<Grid>("SeekRow")!;
        return row.TranslatePoint(new Point(row.Bounds.Width * fraction, 3.5), win)!.Value;
    }

    [AvaloniaFact]
    public void HoverPose_GrowsTheBar_PullsItIn_BlursTheTrackInfo()
    {
        var (win, bar, _) = Show();
        try
        {
            var slider = bar.FindControl<Slider>("SeekSlider")!;
            var track = bar.FindControl<Border>("SeekTrackBackground")!;
            var fill = bar.FindControl<Border>("SeekTrackFill")!;
            var content = bar.FindControl<Grid>("TrackBoxContent")!;
            slider.Value = 0.25;
            Dispatcher.UIThread.RunJobs();

            // Rest: the 3px line along the card's bottom edge, edge to edge, nothing dimmed.
            bar.ApplySeekHover(0);
            var restWidth = track.Width;
            Assert.Equal(3, track.Height);
            Assert.Equal(3, fill.Height);
            Assert.Equal(2, Canvas.GetTop(track));
            Assert.Equal(6, Canvas.GetLeft(track));
            Assert.Equal(slider.Bounds.Width - 12, restWidth, 3);
            Assert.Equal(restWidth * 0.25, fill.Width, 3);
            Assert.Equal(1, content.Opacity);
            Assert.Null(content.Effect);

            // Hover: 7px, grown upward from the same bottom edge, pulled in 5px a side so its
            // own round ends clear the card's corner clip; the fill keeps its share.
            bar.ApplySeekHover(1);
            Assert.Equal(7, track.Height);
            Assert.Equal(7, fill.Height);
            Assert.Equal(Canvas.GetTop(track) + track.Height, 5, 3);
            Assert.Equal(Canvas.GetTop(fill), Canvas.GetTop(track));
            Assert.Equal(11, Canvas.GetLeft(track));
            Assert.Equal(11, Canvas.GetLeft(fill));
            Assert.Equal(restWidth - 10, track.Width, 3);
            Assert.Equal((restWidth - 10) * 0.25, fill.Width, 3);
            Assert.True(content.Opacity < 0.3, $"track info at {content.Opacity}");
            var blur = Assert.IsType<BlurEffect>(content.Effect);
            Assert.True(blur.Radius >= 4, $"blur {blur.Radius}");

            // A position tick while hovered keeps the hover layout (it used to be the helper's).
            slider.Value = 0.5;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(11, Canvas.GetLeft(track));
            Assert.Equal((restWidth - 10) * 0.5, fill.Width, 3);

            // And all of it comes back.
            bar.ApplySeekHover(0);
            Assert.Equal(3, track.Height);
            Assert.Equal(6, Canvas.GetLeft(track));
            Assert.Equal(restWidth, track.Width, 3);
            Assert.Equal(1, content.Opacity);
            Assert.Null(content.Effect);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Times_ShowElapsedAndTimeLeft_AndNeverTakeClicks()
    {
        var (win, bar, player) = Show();
        try
        {
            var times = bar.FindControl<Grid>("SeekHoverTimes")!;
            Assert.False(times.IsHitTestVisible);
            Assert.Equal(0, times.Opacity);

            player.PositionText = "1:25";
            player.RemainingTimeText = "0:35";
            Dispatcher.UIThread.RunJobs();
            var shown = times.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text).ToList();
            Assert.Equal(new[] { "1:25", "-0:35" }, shown);

            // The island's own time set to "song length" shows the length here too.
            player.IslandTimeShowsTotal = true;
            Dispatcher.UIThread.RunJobs();
            shown = times.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text).ToList();
            Assert.Equal(new[] { "1:25", player.DurationText }, shown);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task PointerRestingOnTheLine_ShowsTheHover_CrossingItDoesNot()
    {
        var (win, bar, _) = Show();
        try
        {
            var times = bar.FindControl<Grid>("SeekHoverTimes")!;
            var away = new Point(5, 5);
            win.MouseMove(away);
            Dispatcher.UIThread.RunJobs();

            // Crossing: on and straight off again. Nothing starts.
            win.MouseMove(OnSeekStrip(win, bar));
            Dispatcher.UIThread.RunJobs();
            Assert.False(bar.IsSeekHoverShown);
            win.MouseMove(away);
            Assert.False(await WaitFor(() => bar.IsSeekHoverShown, limitMs: 250));
            Assert.Equal(0, times.GetBaseValue(Visual.OpacityProperty).GetValueOrDefault());

            // Resting: the hover comes after the short rest, and leaves at once.
            win.MouseMove(OnSeekStrip(win, bar));
            Assert.True(await WaitFor(() => bar.IsSeekHoverShown), "hover never came");
            Assert.Equal(1, times.GetBaseValue(Visual.OpacityProperty).GetValueOrDefault());
            win.MouseMove(away);
            Dispatcher.UIThread.RunJobs();
            Assert.False(bar.IsSeekHoverShown);
            Assert.Equal(0, times.GetBaseValue(Visual.OpacityProperty).GetValueOrDefault());
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Press_ShowsTheHoverAtOnce_AndReadsThePointerAgainstThePulledInBar()
    {
        var (win, bar, _) = Show();
        try
        {
            var row = bar.FindControl<Grid>("SeekRow")!;
            var slider = bar.FindControl<Slider>("SeekSlider")!;
            double PressAt(double rowX)
            {
                var at = row.TranslatePoint(new Point(rowX, 3.5), win)!.Value;
                win.MouseDown(at, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.True(bar.IsSeekHoverShown, "a press shows the hover without the rest");
                var value = slider.Value;
                win.MouseUp(at, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                return value;
            }

            // The bar runs from 11px to width − 11px of the row (6 the row hangs past the card + 5).
            var w = row.Bounds.Width;
            Assert.Equal(0, PressAt(11), 2);
            Assert.Equal(1, PressAt(w - 11), 2);
            Assert.Equal(0.5, PressAt(w / 2), 2);
            Assert.Equal(0, PressAt(7), 2);      // on the card, left of the bar: clamped
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task SpeakerHover_OpensThePillAfterARest_AndTheOtherButtonsFadeUnderIt()
    {
        var (win, bar, _) = Show();
        try
        {
            var button = bar.FindControl<Button>("VolumeButton")!;
            var flyout = bar.FindControl<Avalonia.Controls.Primitives.Popup>("VolumeFlyout")!;
            var others = bar.FindControl<StackPanel>("RightButtons")!;
            var onSpeaker = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), win)!.Value;
            var away = new Point(5, 5);

            // Crossing the speaker opens nothing.
            win.MouseMove(onSpeaker);
            Dispatcher.UIThread.RunJobs();
            Assert.True(bar.IsVolumeHoverOpenArmed);
            Assert.False(flyout.IsOpen);
            win.MouseMove(away);
            Dispatcher.UIThread.RunJobs();
            Assert.False(bar.IsVolumeHoverOpenArmed);
            Assert.False(await WaitFor(() => flyout.IsOpen, limitMs: 300));
            Assert.Equal(1, others.Opacity);

            // Resting on it does, with no click, and nothing is muted.
            win.MouseMove(onSpeaker);
            Assert.True(await WaitFor(() => flyout.IsOpen), "the pill never opened on hover");
            Assert.False(((PlayerViewModel)bar.DataContext!).IsMuted);
            Assert.True(await WaitFor(() => others.GetBaseValue(Visual.OpacityProperty).GetValueOrDefault() == 0), "the other buttons stayed");
            Assert.False(others.IsHitTestVisible);

            // Closing brings them back, clickable.
            button.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Assert.Equal(1, others.GetBaseValue(Visual.OpacityProperty).GetValueOrDefault());
            Assert.True(others.IsHitTestVisible);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void DarkThemes_HaveNoRing_ButALighterWash_LightKeepsItsRing()
    {
        EnsureAppStyles();
        var app = Application.Current!;
        Color Brush(string key, ThemeVariant variant)
        {
            Assert.True(app.TryGetResource(key, variant, out var value), $"{key} missing for {variant}");
            return Assert.IsAssignableFrom<ISolidColorBrush>(value).Color;
        }

        Assert.Equal(0, Brush("IslandOutlineBrush", ThemeVariant.Dark).A);
        Assert.InRange(Brush("IslandLiftBrush", ThemeVariant.Dark).A, 0x0C, 0x20);
        Assert.Equal(Colors.White, Color.FromRgb(Brush("IslandLiftBrush", ThemeVariant.Dark).R, Brush("IslandLiftBrush", ThemeVariant.Dark).G, Brush("IslandLiftBrush", ThemeVariant.Dark).B));

        Assert.Equal(0x40, Brush("IslandOutlineBrush", ThemeVariant.Light).A);
        Assert.Equal(0, Brush("IslandLiftBrush", ThemeVariant.Light).A);

        // The dark theme overlays that state the ring themselves follow the base.
        foreach (var name in new[] { "Ink", "Smoke" })
        {
            var overlay = (ResourceDictionary)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(new Uri($"avares://Noctis.UI/Assets/Themes/{name}.axaml"));
            Assert.True(overlay.TryGetResource("IslandOutlineBrush", ThemeVariant.Dark, out var ring), name);
            Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(ring).Color.A);
        }
    }
}
