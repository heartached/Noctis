using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Home's yearly story card (owner 12-19, hint V1): its entrance (the card rises and fades in
/// while Home's content glides down to make room), its fold when Later, the x or Play put it
/// away, and how it fits the page width. Motion follows the app's rules: transitions with
/// CubicBezierEase (SplineEasing is broken here), RenderTransform moved by a
/// TransformOperationsTransition (a code-built Animation can't animate it); reduced motion: it
/// simply appears.
/// </summary>
public partial class HomeView
{
    /// <summary>The mockup's curves: open (fast start, soft landing), soft (the parts), close.</summary>
    private static readonly CubicBezierEase OpenEase = new(0.16, 1.0, 0.3, 1.0);
    private static readonly CubicBezierEase SoftEase = new(0.22, 0.8, 0.24, 1.0);
    private static readonly CubicBezierEase CloseEase = new(0.4, 0.0, 1.0, 1.0);

    /// <summary>The card narrower than this: the faint year steps out first.</summary>
    internal const double StoryYearMinWidth = 860;
    /// <summary>The text beside the covers narrower than this: the supporting line steps out.</summary>
    internal const double StoryLineMinWidth = 300;
    /// <summary>The covers' column (26 + 160 + 28) and the card's own edge.</summary>
    private const double StoryArtColumn = 214, StoryEdge = 26, StoryNarrowEdge = 14, StoryYearReserve = 250;

    /// <summary>Whether to move at all (the app's reduce-motion switch or the system's); tests set it.</summary>
    internal static Func<Visual, bool> ReducesMotion { get; set; } =
        v => Controls.TransportGlyph.GetReduceMotion(v) || RecapDialog.SystemReducesMotion();

    private int _storyMotion;
    private bool _storyFolding;
    private HomeStoryCard? _storyCardTexts;

    private void InitStoryCard()
    {
        StoryCardHost.SizeChanged += (_, e) => { if (e.WidthChanged) FitStoryCard(); };
    }

    /// <summary>The view model's card shown or put away: the entrance or the fold (no motion when
    /// <paramref name="animate"/> is off: a page opened with the card already there).</summary>
    private void SyncStoryCard(bool animate)
    {
        var vm = _orderVm;
        WatchStoryTexts(vm?.StoryCard);
        var shown = vm is { IsStoryCardShown: true, StoryCard: not null };
        if (shown)
        {
            if (StoryCardHost.IsVisible && !_storyFolding) { FitStoryCard(); return; }
            EnterStoryCard(animate);
        }
        else if (StoryCardHost.IsVisible && !_storyFolding)
            FoldStoryCard(animate);
    }

    /// <summary>A language switch re-words the card: it fits again (a longer button may need room).</summary>
    private void WatchStoryTexts(HomeStoryCard? card)
    {
        if (ReferenceEquals(card, _storyCardTexts)) return;
        if (_storyCardTexts != null) _storyCardTexts.PropertyChanged -= OnStoryTextsChanged;
        _storyCardTexts = card;
        if (card != null) card.PropertyChanged += OnStoryTextsChanged;
    }

    private void OnStoryTextsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        Dispatcher.UIThread.Post(FitStoryCard, DispatcherPriority.Loaded);

    private void EnterStoryCard(bool animate)
    {
        var generation = ++_storyMotion;
        _storyFolding = false;
        StoryCardHost.IsVisible = true;
        RestStoryPoses();
        var width = SectionsPanel.Bounds.Width > 0 ? SectionsPanel.Bounds.Width : PageScroll.Viewport.Width;
        if (width > 0)
        {
            var pad = StoryCardHost.Margin.Left + StoryCardHost.Margin.Right;
            FitStoryCard(width - pad);
        }
        if (!animate || VisualRoot == null || ReducesMotion(this) || width <= 0) return;

        // How far Home's content glides: the card with its margins.
        StoryCardHost.Measure(new Size(width, double.PositiveInfinity));
        var drop = StoryCardHost.DesiredSize.Height;
        if (PageScroll.Offset.Y > 1)
        {
            // Scrolled down: the page keeps what the user is reading in place, no motion.
            PageScroll.Offset = new Vector(PageScroll.Offset.X, PageScroll.Offset.Y + drop);
            return;
        }

        // The start of every part (hint.js runV1), then the rest pose with its timing.
        Pose(SectionsPanel, $"translateY({-drop}px)", null);
        Pose(StoryCard, "translateY(14px) scale(0.985)", 0);
        Pose(StoryBackdrop, "scale(1.18)", null);
        Pose(StoryFrontCover, "translateY(8px) scale(0.9)", 0);
        Pose(StoryBackCover, "translateX(-14px) rotate(0deg)", 0);
        Pose(StoryLabel, "translateY(10px)", 0);
        Pose(StoryTitle, "translateY(10px)", 0);
        Pose(StoryLine, "translateY(10px)", 0);
        Pose(StoryPlay, "translateY(8px)", 0);
        Pose(StoryLater, "translateY(8px)", 0);
        Pose(StoryYear, "translateX(30px)", 0);
        Pose(StoryHide, null, 0);

        Go(SectionsPanel, "translateY(0px)", null, 0, 760, OpenEase);
        Go(StoryCard, "translateY(0px) scale(1)", 1, 120, 760, SoftEase);
        Go(StoryBackdrop, "scale(1)", null, 0, 2600, SoftEase);
        Go(StoryFrontCover, "translateY(0px) scale(1)", 1, 300, 800, SoftEase);
        Go(StoryBackCover, "translateX(0px) rotate(7deg)", 0.8, 520, 900, SoftEase);
        Go(StoryLabel, "translateY(0px)", 1, 420, 700, SoftEase);
        Go(StoryTitle, "translateY(0px)", 1, 510, 700, SoftEase);
        Go(StoryLine, "translateY(0px)", 1, 600, 700, SoftEase);
        Go(StoryPlay, "translateY(0px)", 1, 720, 650, SoftEase);
        Go(StoryLater, "translateY(0px)", 1, 790, 650, SoftEase);
        Go(StoryYear, "translateX(0px)", 1, 600, 1400, SoftEase);
        Go(StoryHide, null, 1, 1000, 500, SoftEase);

        // Settled: the parts drop their transitions (nothing else should glide them).
        DispatcherTimer.RunOnce(() => { if (generation == _storyMotion) RestStoryPoses(); }, TimeSpan.FromMilliseconds(2700));
    }

    private void FoldStoryCard(bool animate)
    {
        var generation = ++_storyMotion;
        if (!animate || VisualRoot == null || ReducesMotion(this))
        {
            StoryCardHost.IsVisible = false;
            RestStoryPoses();
            return;
        }
        var drop = StoryCardHost.Bounds.Height + StoryCardHost.Margin.Top + StoryCardHost.Margin.Bottom;
        _storyFolding = true;
        Go(StoryCard, "translateY(0px) scale(0.97)", 0, 0, 220, CloseEase);
        DispatcherTimer.RunOnce(() =>
        {
            if (generation != _storyMotion) return;
            _storyFolding = false;
            StoryCardHost.IsVisible = false;
            RestStoryPoses();
            if (PageScroll.Offset.Y > 1) return;
            // The content was below the card: it starts there and glides up.
            Pose(SectionsPanel, $"translateY({drop}px)", null);
            Go(SectionsPanel, "translateY(0px)", null, 0, 520, OpenEase);
        }, TimeSpan.FromMilliseconds(230));
    }

    /// <summary>Every part at rest, with no transition (the XAML's own pose).</summary>
    private void RestStoryPoses()
    {
        foreach (var c in new Control[] { SectionsPanel, StoryCard, StoryBackdrop, StoryFrontCover, StoryLabel, StoryTitle,
                     StoryLine, StoryPlay, StoryLater, StoryYear, StoryHide })
        {
            c.Transitions = null;
            c.RenderTransform = null;
            c.Opacity = 1;
        }
        StoryBackCover.Transitions = null;
        StoryBackCover.RenderTransform = TransformOperations.Parse("rotate(7deg)");
        StoryBackCover.Opacity = 0.8;
    }

    private static void Pose(Control c, string? transform, double? opacity)
    {
        c.Transitions = null;
        if (transform != null) c.RenderTransform = TransformOperations.Parse(transform);
        if (opacity is { } o) c.Opacity = o;
    }

    /// <summary>Moves <paramref name="c"/> from its pose to <paramref name="transform"/> /
    /// <paramref name="opacity"/> after <paramref name="delayMs"/> over <paramref name="ms"/>.</summary>
    private static void Go(Control c, string? transform, double? opacity, double delayMs, double ms, Avalonia.Animation.Easings.Easing ease)
    {
        var transitions = new Transitions();
        var delay = TimeSpan.FromMilliseconds(delayMs);
        var duration = TimeSpan.FromMilliseconds(ms);
        if (transform != null)
            transitions.Add(new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Delay = delay, Duration = duration, Easing = ease });
        if (opacity != null)
            transitions.Add(new DoubleTransition { Property = Visual.OpacityProperty, Delay = delay, Duration = duration, Easing = ease });
        c.Transitions = transitions;
        if (transform != null) c.RenderTransform = TransformOperations.Parse(transform);
        if (opacity is { } o) c.Opacity = o;
    }

    /// <summary>
    /// Fits the card to its width: the faint year steps out first, then the supporting line,
    /// then the covers (only when the two buttons no longer fit side by side beside them); the
    /// buttons wrap rather than clip. Width in the page's own units (Interface Size scales it).
    /// </summary>
    internal void FitStoryCard() => FitStoryCard(StoryCardHost.Bounds.Width);

    private void FitStoryCard(double width)
    {
        if (!StoryCardHost.IsVisible || width <= 0) return;
        var yearShown = width >= StoryYearMinWidth;
        var right = yearShown ? StoryYearReserve : StoryEdge;
        StoryPlay.Measure(Size.Infinity);
        StoryLater.Measure(Size.Infinity);
        var buttons = StoryPlay.DesiredSize.Width + StoryButtons.ItemSpacing + StoryLater.DesiredSize.Width;
        var artShown = width - StoryArtColumn - right >= buttons;
        var left = artShown ? 0 : StoryEdge;
        // The narrowest page: the edges give way before a button would.
        var widest = Math.Max(StoryPlay.DesiredSize.Width, StoryLater.DesiredSize.Width);
        if (!artShown && width - 2 * StoryEdge < widest) left = right = StoryNarrowEdge;
        var text = width - (artShown ? StoryArtColumn : left) - right;
        StoryYear.IsVisible = yearShown;
        StoryArt.IsVisible = artShown;
        StoryLine.IsVisible = text >= StoryLineMinWidth;
        // The label sits level with the x: it keeps 24 px clear of it, on the x's side whichever
        // way the words read (a right-to-left column mirrors its margins).
        StoryLabel.Margin = StoryText.FlowDirection == Avalonia.Media.FlowDirection.RightToLeft
            ? new Thickness(24, 0, 0, 0) : new Thickness(0, 0, 24, 0);
        var margin = StoryText.Margin;
        StoryText.Margin = new Thickness(left, margin.Top, right, margin.Bottom);
    }
}
