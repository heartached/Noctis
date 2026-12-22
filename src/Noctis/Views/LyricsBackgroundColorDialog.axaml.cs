using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// The lyrics page's Lyrics Background pop-up (Discord 12-17, owner's design A; it grew out of
/// the Background Color pop-up and keeps its shell): what the playing song shows and why, then
/// one exclusive Artwork | Solid | Gradient | Video switch with that mode's options, in the
/// shared rounded pill shell, on a <see cref="LyricsBackgroundViewModel"/>. Every pick runs the
/// lyrics page's or Settings' own command, so the page behind repaints at once and the choice
/// is saved as before. Nothing is pending, so the X, Escape and a click outside all just close.
/// Opened by the island's ⋯ › Lyrics Background and Settings › Lyrics › Lyrics background
/// (<see cref="ShowAsync"/>).
/// </summary>
public partial class LyricsBackgroundColorDialog : Window
{
    // Switching modes: the shared pill slides to the chosen label as the artist page's tab pill
    // does (SlidingPillStrip's time and ease, owner 12-18), that mode's choices fade in, rising a
    // few pixels, and the body's height glides to theirs. Ease-out-quint, as the queue toast settles.
    private static readonly Avalonia.Animation.Easings.Easing Settle = new CubicBezierEase(0.22, 1, 0.36, 1);
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(200);
    /// <summary>The body's height glide between two modes (owner 12-18: about 200 to 250 ms, ease-out).</summary>
    internal static readonly TimeSpan HeightGlideDuration = TimeSpan.FromMilliseconds(240);
    /// <summary>Ease-out-cubic: softer than Settle, so the card's edge is seen moving the whole way.</summary>
    private static readonly Avalonia.Animation.Easings.Easing HeightEase = new CubicBezierEase(0.33, 1, 0.68, 1);
    private const double FadeRise = 8;

    public LyricsBackgroundColorDialog()
    {
        InitializeComponent();
        // On the window, not the host: outside the card the host draws nothing hit-testable,
        // so a press there reaches the window alone (as in SongsViewOptionsDialog).
        AddHandler(PointerPressedEvent, OnBackdropPointerPressed, RoutingStrategies.Tunnel);

        SegmentGrid.SizeChanged += (_, _) => PlaceIndicator(animate: false);
        foreach (var segment in Segments)
            segment.PropertyChanged += (_, e) =>
            {
                if (e.Property == ToggleButton.IsCheckedProperty && e.NewValue is true) PlaceIndicator(animate: IsLoaded);
            };
        foreach (var panel in new Control[] { ArtworkPanel, SolidPanel, GradientPanel, VideoPanel })
            panel.PropertyChanged += (_, e) =>
            {
                if (e.Property != IsVisibleProperty || e.NewValue is not true || !IsLoaded) return;
                GlideModeBody(panel);
                FadeIn(panel);
            };

        // A pick repaints the page behind; once the picks stop, the blur is re-taken.
        DataContextChanged += (_, _) => WatchPicks(DataContext as LyricsBackgroundViewModel);
        Closed += (_, _) => WatchPicks(null);
    }

    /// <summary>Opens the pop-up over <paramref name="owner"/> on the app's model (made here
    /// for a page without the app around it, as in tests, and freed on close).</summary>
    public static async Task ShowAsync(Window owner, LyricsViewModel lyrics)
    {
        var main = owner.DataContext as MainWindowViewModel ?? App.Services?.GetService(typeof(MainWindowViewModel)) as MainWindowViewModel;
        var shared = main?.LyricsBackground is { } m && ReferenceEquals(m.Lyrics, lyrics) ? m : null;
        var model = shared ?? new LyricsBackgroundViewModel(lyrics, lyrics.Player, LyricsBackgroundOverrides.Settings);
        var dialog = new LyricsBackgroundColorDialog { DataContext = model };
        try
        {
            DialogHelper.SizeToOwner(dialog, owner);
            model.Refresh();
            await dialog.ShowDialog(owner);
        }
        finally
        {
            if (shared is null) model.Dispose();
        }
    }

    // ── Room: the card never runs off a short window; its body scrolls instead ──

    /// <summary>Kept free above and below the card (the host's gutter).</summary>
    private const double CardInset = 48;
    /// <summary>The header and a little of the body always show.</summary>
    internal const double MinCardHeight = 260;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClientSizeProperty || change.Property == UiScale.AppliedProperty) FitCard();
    }

    private void FitCard()
    {
        // ClientSize already changes inside InitializeComponent, before the field is set.
        if (PickerCard is not { } card) return;
        var room = UiScale.ContentSize(this).Height - CardInset;
        card.MaxHeight = room > 0 ? Math.Max(room, MinCardHeight) : double.PositiveInfinity;
    }

    // ── Files ──

    private async Task<string?> PickVideoAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localization.Loc.T("Picker.ChooseLyricsBackground"),
            AllowMultiple = false,
            FileTypeFilter = LyricsBackgroundOverrides.MediaFilter,
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    /// <summary>Songs and albums with their own: the existing picker, over this pop-up.</summary>
    private async void OnOwnVideosClick(object? sender, RoutedEventArgs e)
    {
        // async void: an escaped exception would crash the app.
        try
        {
            await LyricsBackgroundOverrides.OpenPickerAsync(this);
            _watched?.Refresh();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LyricsBackground] picker failed: {ex.Message}");
        }
    }

    /// <summary>How long after the last pick the blur is re-taken: the page repaints at once
    /// (the background is a plain binding), and a quick run of picks costs one capture.</summary>
    private static readonly TimeSpan BackdropRetakeDelay = TimeSpan.FromMilliseconds(150);
    private LyricsBackgroundViewModel? _watched;
    private int _pickGeneration;

    /// <summary>The wait between the last pick and the re-take (Task.Delay). Tests swap in a
    /// wait they end themselves: timing it by the wall clock made "nothing while picking"
    /// depend on how long the test thread's next frames took (a slow frame under load ran past
    /// the 150 ms and the re-take landed inside the check).</summary>
    internal Func<TimeSpan, Task> RetakeDelay { get; set; } = Task.Delay;

    private void WatchPicks(LyricsBackgroundViewModel? vm)
    {
        if (_watched != null)
        {
            _watched.PropertyChanged -= OnPickChanged;
            if (_watched.PickFile == PickVideoAsync) _watched.PickFile = null;
        }
        _watched = vm;
        if (vm != null)
        {
            vm.PropertyChanged += OnPickChanged;
            vm.PickFile = PickVideoAsync;
        }
    }

    private async void OnPickChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // What the page shows changed: the colour (its brush), the mode, the motion, a video.
        if (e.PropertyName is not (nameof(LyricsBackgroundViewModel.StatusBrush) or nameof(LyricsBackgroundViewModel.ChoiceText)
            or nameof(LyricsBackgroundViewModel.ActiveMode) or nameof(LyricsBackgroundViewModel.Shown))) return;
        // Only the last of a quick run of picks re-takes it (and none once closed).
        var generation = ++_pickGeneration;
        await RetakeDelay(BackdropRetakeDelay);
        if (generation != _pickGeneration || _watched is null) return;
        await Host.RefreshBackdropAsync();
    }

    private RadioButton[] Segments => new[] { ArtworkSegment, SolidSegment, GradientSegment, VideoSegment };

    /// <summary>Puts the shared pill on the checked label's laid-out box (quarters round to
    /// whole pixels): in place at first, sliding after.</summary>
    private void PlaceIndicator(bool animate)
    {
        var checkedSegment = Array.Find(Segments, s => s.IsChecked == true);
        SegIndicator.IsVisible = checkedSegment is not null;
        if (checkedSegment is not { Bounds: { Width: > 0 } cell }) return;
        SegIndicator.Width = cell.Width;
        SegIndicator.Height = cell.Height;
        SegIndicator.Transitions = animate
            ? new Transitions { new TransformOperationsTransition { Property = RenderTransformProperty, Duration = Noctis.Controls.SlidingPillStrip.SlideDuration, Easing = Noctis.Controls.SlidingPillStrip.SlideEase } }
            : null;
        SegIndicator.RenderTransform = Translate(cell.X, cell.Y);
    }

    private Transitions? _heightGlide;
    private int _glideRun;

    /// <summary>
    /// The body takes the incoming mode's height, gliding from the one on screen (owner 12-18:
    /// Artwork's one row kept the tallest mode's room under it). Pinned at the height shown now
    /// with no transition, then eased to the incoming panel's natural height from the next frame,
    /// clipped meanwhile so a taller mode opens downwards instead of spilling; once it has
    /// played the body sizes itself again (a Drift / Kawarp knob row then opens on its own).
    /// A switch during a glide carries on from where the body is.
    /// </summary>
    private void GlideModeBody(Control incoming)
    {
        var from = ModeBody.Bounds.Height;
        var width = ModeBody.Bounds.Width;
        if (from <= 0 || width <= 0) return;
        incoming.Measure(new Size(width, double.PositiveInfinity));
        var to = incoming.DesiredSize.Height;
        var run = ++_glideRun;
        ModeBody.ClipToBounds = true;
        ModeBody.Transitions = null;
        ModeBody.Height = from;
        Dispatcher.UIThread.Post(() =>
        {
            if (run != _glideRun) return;
            ModeBody.Transitions = _heightGlide ??= new Transitions
            {
                new DoubleTransition { Property = HeightProperty, Duration = HeightGlideDuration, Easing = HeightEase },
            };
            ModeBody.Height = to;
        }, DispatcherPriority.Render);
        _ = SettleModeBodyAsync(run);
    }

    /// <summary>After the glide: no pinned height, no clip. Task.Delay as AddToPlaylistDialog's
    /// swap settles (a DispatcherTimer's ~15.6 ms tick grid stretches a short wait).</summary>
    private async Task SettleModeBodyAsync(int run)
    {
        await Task.Delay(HeightGlideDuration + TimeSpan.FromMilliseconds(30));
        if (run != _glideRun) return;
        ModeBody.Transitions = null;
        ModeBody.Height = double.NaN;
        ModeBody.ClipToBounds = false;
    }

    /// <summary>
    /// Fades a mode's choices in. Two steps: the start (clear, a little low) with no
    /// transitions, then the end once they are on (a code-built Animation can't drive
    /// RenderTransform here; a transition can).
    /// </summary>
    private static void FadeIn(Control panel)
    {
        panel.Transitions = null;
        panel.Opacity = 0;
        panel.RenderTransform = Translate(0, FadeRise);
        Dispatcher.UIThread.Post(() =>
        {
            panel.Transitions = new Transitions
            {
                new DoubleTransition { Property = OpacityProperty, Duration = FadeDuration, Easing = Settle },
                new TransformOperationsTransition { Property = RenderTransformProperty, Duration = FadeDuration, Easing = Settle },
            };
            panel.Opacity = 1;
            panel.RenderTransform = Translate(0, 0);
        });
    }

    private static TransformOperations Translate(double x, double y)
    {
        var builder = TransformOperations.CreateBuilder(1);
        builder.AppendTranslate(x, y);
        return builder.Build();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Handled here so the key never reaches anything else; PillDialogHost turns the
        // Close into the animated one.
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        base.OnKeyDown(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // Inside the card (its rounded corners included) is the card's business.
        if (new Rect(PickerCard.Bounds.Size).Contains(e.GetPosition(PickerCard))) return;
        e.Handled = true;
        Close();
    }
}
