using Avalonia;
using Avalonia.Animation;
using Easing = Avalonia.Animation.Easings.Easing;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;

namespace Noctis.Views;

/// <summary>
/// One motion for every sidebar width change: hover expand, the hidden sidebar peeking in,
/// and pin / unpin (setting, Ctrl+B, the drag grip). Owner 11-26: the sidebar animations felt
/// "very choppy and laggy". Causes it fixes:
/// <list type="bullet">
/// <item>The rail's Width animated with the whole sidebar (nav rows, playlist list, trimmed
/// labels) measured and arranged again every frame. While it moves, the content is held at
/// the wider of the two widths, so a frame only re-sizes the rail's frame and clip.</item>
/// <item>Collapsing dropped the labels and re-centred the icons on the first frame, so the
/// icons jumped to the middle of the still-wide rail and slid back. The caller now drops the
/// expanded layout once the rail got narrow (<paramref name="settled"/> of MoveTo).</item>
/// <item>Pin / unpin moved the page's left margin in one step while the rail was still
/// growing or shrinking. The page now takes its new margin at once (one layout) and is
/// slid from where it was with a render transform, on the rail's curve.</item>
/// </list>
/// Owner 12-17 ("smoother and cleaner"), measured in SidebarOpenCloseMotionTests:
/// <list type="bullet">
/// <item>Open took 240 ms and close 200 ms on a quint curve that covered a third of the way
/// in the first frame and then crawled; now both take <see cref="Duration"/> on one
/// cubic ease-out, also the page's slide.</item>
/// <item>The held content was only cut by the rail's moving edge: labels were sliced
/// mid-word, the selected pill and the dividers ran flat into the edge and snapped to the
/// circle at the end, the PLAYLISTS / PLUGINS headings popped in (the playlists jumped
/// 22 px) and a folder's playlists jumped 24 px sideways. Every frame now derives all of it
/// from the rail's own animated width (<see cref="Reveal"/>), so nothing arrives early or
/// late and a reversal mid-way is continuous.</item>
/// <item>The settle ran on a timer started before the first frame, so it fired up to a frame
/// before the rail got there. It now settles when the rail arrives (timer as a fallback).</item>
/// </list>
/// </summary>
internal sealed class SidebarMotion
{
    /// <summary>Open and close alike, and the pinned page's slide.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(240);
    /// <summary>Hover intent: crossing the rail on the way to the window edge does not open it.</summary>
    public static readonly TimeSpan HoverOpenDelay = TimeSpan.FromMilliseconds(70);
    /// <summary>Leaving by a few pixels (or jitter on the rail's edge) does not snap it shut.</summary>
    public static readonly TimeSpan HoverCloseDelay = TimeSpan.FromMilliseconds(180);
    /// <summary>Ease-out (cubic): quick start, soft settle, no overshoot, both ways. The quint
    /// before it (0.22, 1, 0.36, 1) moved 47 of 160 px in the first frame.</summary>
    public static readonly Easing Ease = new CubicBezierEase(0.33, 1, 0.68, 1);
    /// <summary>Labels are fully faded out at this share of the way from open to the rail.</summary>
    public const double LabelFadeStart = 0.4;

    private const double RailWidth = SidebarEdgePeek.RailWidth;

    private readonly Border _rail;
    private readonly Control? _content;
    private readonly DoubleTransition _width;
    private readonly Transitions _railTransitions;
    private int _epoch;
    /// <summary>The content's held width while a move runs; NaN at rest.</summary>
    private double _hold = double.NaN;
    /// <summary>The open width the labels' fade and the headings' fold are measured against
    /// (0: both ends are open, e.g. a new saved width: nothing fades).</summary>
    private double _openWidth;
    private double _target;
    private Action? _settled;
    // What the frames changed, so the rest state gets back exactly what it had.
    private readonly HashSet<Control> _clipped = new();
    private readonly HashSet<Control> _faded = new();
    private readonly Dictionary<Panel, double> _folded = new();
    private readonly HashSet<Control> _shifted = new();

    public SidebarMotion(Border rail, Control? content)
    {
        _rail = rail;
        _content = content;
        _width = new DoubleTransition { Property = Layoutable.WidthProperty, Duration = Duration, Easing = Ease };
        _railTransitions = new Transitions { _width };
        _rail.Transitions = _railTransitions;
        _rail.PropertyChanged += OnRailPropertyChanged;
    }

    /// <summary>Whether the next move plays (off when the rail isn't on screen yet, or with
    /// reduced motion), so startup and hidden states land at once.</summary>
    private bool CanAnimate(Visual v) =>
        v.IsEffectivelyVisible && TopLevel.GetTopLevel(v) is { IsVisible: true }
        && !Noctis.Controls.TransportGlyph.GetReduceMotion(v);

    /// <summary>The rail's target width (not the in-flight animated value).</summary>
    public double TargetWidth => _rail.GetBaseValue(Layoutable.WidthProperty) is { HasValue: true } b ? b.Value : _rail.Width;

    /// <summary>Whether a move is under way.</summary>
    public bool IsMoving => !double.IsNaN(_hold);

    /// <summary>Animate the rail to <paramref name="width"/>; <paramref name="settled"/> runs
    /// once it got there, unless a later move or snap replaced this one.</summary>
    public void MoveTo(double width, Action? settled = null)
    {
        var epoch = ++_epoch;
        var current = _rail.Width; // the animated value while a move is in flight
        if (!CanAnimate(_rail) || current.Equals(width) && TargetWidth.Equals(width))
        {
            Snap(width);
            settled?.Invoke();
            return;
        }
        if (IsMoving)
        {
            // Reversed or re-aimed mid-way: carry on from where everything is drawn now.
            if (width > RailWidth) _openWidth = width;
            else if (_openWidth <= 0) _openWidth = _hold; // a new width's move turned into a close
        }
        else
        {
            _openWidth = current > RailWidth + 0.5 && width > RailWidth + 0.5 ? 0 : Math.Max(current, width);
        }
        // Hold the content at the wider width: only the rail's frame and clip change per frame.
        var hold = Math.Max(current, width);
        if (IsMoving) hold = Math.Max(hold, _hold);
        _hold = hold;
        _target = width;
        _settled = settled;
        if (_content != null)
        {
            _content.HorizontalAlignment = HorizontalAlignment.Left;
            _content.Width = hold;
        }
        Reveal(current); // the first frame is drawn right, before the rail moves
        _width.Duration = Duration;
        _rail.Width = width;
        // Settles when the rail arrives (OnRailPropertyChanged); this only covers a rail that
        // stopped getting frames (window hidden mid-move).
        DispatcherTimer.RunOnce(() =>
        {
            if (epoch == _epoch && IsMoving) Arrive();
        }, Duration + TimeSpan.FromMilliseconds(150));
    }

    private void OnRailPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Layoutable.WidthProperty || !IsMoving) return;
        // The transition's frames come through here; it got there when the drawn width is the set one.
        var w = _rail.Width;
        if (Math.Abs(w - _target) < 0.01 && Math.Abs(TargetWidth - _target) < 0.01)
        {
            Arrive();
            return;
        }
        Reveal(w);
    }

    private void Arrive()
    {
        var settled = _settled;
        ++_epoch;
        Release();
        settled?.Invoke();
    }

    /// <summary>Set the width with no animation (hidden / shown, startup), cancelling any move.</summary>
    public void Snap(double width)
    {
        ++_epoch;
        _rail.Transitions = null; // drops an in-flight move
        _rail.Width = width;
        _rail.Transitions = _railTransitions;
        Release();
    }

    private void Release()
    {
        _hold = double.NaN;
        _settled = null;
        ClearReveal();
        if (_content == null) return;
        _content.Width = double.NaN;
        _content.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    /// <summary>
    /// One frame of the move, all of it from the rail's animated width <paramref name="w"/>:
    /// <list type="bullet">
    /// <item>Rows (ListBoxItem, Button.rail-action) and dividers (Border.rail-divider) end the
    /// same inset from the rail's edge as at rest, cut with their own round end: the selected
    /// pill shrinks to the circle as one shape. Never narrower than on the 60 px rail (a peek
    /// from nothing is cut by the rail's own edge, as before).</item>
    /// <item>Labels (.rail-label) fade out over the first part of the way to the rail and in
    /// over the last part of the way open; their layout is held, so they never re-trim.</item>
    /// <item>Headings (Panel.rail-fold, hidden on the rail) fold to nothing on the same curve,
    /// so the playlists under them slide instead of jumping.</item>
    /// <item>A folder's playlists (Border.rail-indent, hidden on the rail) slide their art
    /// from the rail's column to the indented one.</item>
    /// </list>
    /// </summary>
    internal void Reveal(double w)
    {
        if (_content == null || !IsMoving) return;
        var hold = _hold;
        var p = _openWidth <= 0 ? 1
            : _openWidth <= RailWidth + 0.5 ? 0
            : Math.Clamp((w - RailWidth) / (_openWidth - RailWidth), 0, 1);
        var fade = LabelFade(p);
        // The rail is drawn on whole pixels (layout rounding): cut the rows where its edge is.
        if (_rail.UseLayoutRounding && TopLevel.GetTopLevel(_rail) is { } top)
            w = LayoutHelper.RoundLayoutValueUp(w, top.RenderScaling);
        // How much narrower than the content's laid-out width the rail is drawn. Read against
        // the content's bounds from the same layout pass as the rows' (the first frame comes
        // before the held width was laid out), never narrower than the 60 px rail.
        var cut = Math.Max(0, _content.Bounds.Width - Math.Max(w, RailWidth));
        foreach (var v in _content.GetVisualDescendants())
        {
            if (v is not Control c) continue;
            if (c is ListBoxItem || c is Button b && b.Classes.Contains("rail-action"))
            {
                ClipRow(c, cut);
            }
            else if (c.Classes.Contains("rail-label"))
            {
                _faded.Add(c);
                c.Opacity = fade;
            }
            else if (c.Classes.Contains("rail-divider"))
            {
                _clipped.Add(c);
                c.Clip = new RectangleGeometry(new Rect(0, 0, Math.Max(0, c.Bounds.Width - cut), c.Bounds.Height));
            }
            else if (c is Panel { Children.Count: > 0 } fold && c.Classes.Contains("rail-fold"))
            {
                var heading = fold.Children[0];
                if (!heading.IsVisible) continue;
                // Its own height, read once: the heading keeps its layout (no re-measure) and
                // takes less room by a negative margin, cut to the room it takes.
                if (!_folded.TryGetValue(fold, out var full))
                {
                    if (heading.DesiredSize.Height <= 0) heading.Measure(new Size(hold, double.PositiveInfinity));
                    full = heading.DesiredSize.Height;
                    _folded[fold] = full;
                }
                var m = fold.Margin;
                fold.Margin = new Thickness(m.Left, m.Top, m.Right, -full * (1 - p));
                fold.Clip = new RectangleGeometry(new Rect(-1, 0, hold + 2, full * p));
                fold.Opacity = fade;
            }
            else if (c.Classes.Contains("rail-indent") && c.IsVisible && c.GetVisualParent() is Control row)
            {
                _shifted.Add(row);
                var indent = c.Width + c.Margin.Left + c.Margin.Right;
                row.RenderTransform = new TranslateTransform(-indent * (1 - p), 0);
            }
        }
    }

    /// <summary>Labels: gone by <see cref="LabelFadeStart"/> of the way open, full when open.</summary>
    internal static double LabelFade(double p)
    {
        var x = Math.Clamp((p - LabelFadeStart) / (1 - LabelFadeStart), 0, 1);
        return x * x * (3 - 2 * x);
    }

    private void ClipRow(Control row, double cut)
    {
        var h = row.Bounds.Height;
        var width = row.Bounds.Width;
        if (h <= 0 || width <= 0) return;
        _clipped.Add(row);
        // An open folder's header draws the tray behind its playlists (taller than the row).
        var tray = row.DataContext is Noctis.Models.PlaylistNavItem { IsGroupHeader: true }
            ? row.GetVisualDescendants().OfType<Border>().FirstOrDefault(t => t.Classes.Contains("group-tray"))
            : null;
        var height = Math.Max(h, tray is { IsEffectivelyVisible: true } && !double.IsNaN(tray.Height) ? tray.Height : 0);
        var visible = Math.Max(0, width - cut);
        var radius = Math.Min(h / 2, visible / 2);
        row.Clip = new RectangleGeometry(new Rect(0, 0, visible, height), radius, radius);
    }

    /// <summary>Back to the plain layout: every per-frame value goes.</summary>
    private void ClearReveal()
    {
        foreach (var c in _clipped) c.ClearValue(Visual.ClipProperty);
        foreach (var c in _faded) c.ClearValue(Visual.OpacityProperty);
        foreach (var f in _folded.Keys)
        {
            f.ClearValue(Layoutable.MarginProperty);
            f.ClearValue(Visual.OpacityProperty);
            f.ClearValue(Visual.ClipProperty);
        }
        foreach (var c in _shifted) c.ClearValue(Visual.RenderTransformProperty);
        _clipped.Clear();
        _faded.Clear();
        _folded.Clear();
        _shifted.Clear();
    }

    /// <summary>Give <paramref name="page"/> its left margin at once, dropping any slide in
    /// flight (the sidebar hidden / shown, or its edge dragged: the page follows the pointer).</summary>
    public static void PlacePage(Layoutable page, double left)
    {
        var m = page.Margin;
        page.Margin = new Thickness(left, m.Top, m.Right, m.Bottom);
        if (page.RenderTransform is not TranslateTransform t) return;
        var slide = t.Transitions;
        t.Transitions = null;
        t.X = 0;
        t.Transitions = slide;
    }

    /// <summary>Give <paramref name="page"/> its new left margin in one layout, and slide it
    /// there from where it is drawn now with its TranslateTransform, on the rail's curve.</summary>
    public static void SlidePage(Layoutable page, double left)
    {
        var drawnAt = page.Margin.Left;
        var t = page.RenderTransform as TranslateTransform;
        if (t != null) drawnAt += t.X;
        var m = page.Margin;
        page.Margin = new Thickness(left, m.Top, m.Right, m.Bottom);
        if (t == null) return;
        var slide = t.Transitions?.OfType<DoubleTransition>().FirstOrDefault(x => x.Property == TranslateTransform.XProperty);
        var saved = t.Transitions;
        t.Transitions = null;
        var animate = page is Visual v && v.IsEffectivelyVisible && TopLevel.GetTopLevel(v) is { IsVisible: true }
                      && !Noctis.Controls.TransportGlyph.GetReduceMotion(v) && !drawnAt.Equals(left);
        t.X = animate ? drawnAt - left : 0;
        t.Transitions = saved;
        if (!animate) return;
        if (slide != null)
        {
            slide.Duration = Duration;
            slide.Easing = Ease;
        }
        t.X = 0;
    }
}
