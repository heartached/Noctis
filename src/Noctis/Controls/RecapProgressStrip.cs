using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering;
using Noctis.ViewModels;

namespace Noctis.Controls;

/// <summary>
/// The story's progress along the top edge (12-20): one thin segment per slide across the
/// width, filling over its slide's time, in the reading direction. A click on a segment plays
/// that slide from its start. Drawn, not laid out: it changes every frame.
/// </summary>
public sealed class RecapProgressStrip : Control, ICustomHitTest
{
    /// <summary>A segment's line and the gap between two.</summary>
    internal const double LineHeight = 3, Gap = 4;

    private static readonly IBrush Track = new ImmutableSolidColorBrush(Color.FromArgb(0x47, 0xFF, 0xFF, 0xFF));
    private static readonly IBrush Fill = Brushes.White;

    private RecapViewModel? _vm;

    public RecapProgressStrip()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    /// <summary>The story whose slides the segments show.</summary>
    public RecapViewModel? Player
    {
        get => _vm;
        set
        {
            _vm = value;
            InvalidateVisual();
        }
    }

    private int Count => _vm?.Playback?.Count ?? 0;
    private bool RightToLeft => _vm?.Assets?.Texts.RightToLeft == true;

    /// <summary>Segment <paramref name="slide"/>'s line, in the strip's own space.</summary>
    internal Rect SegmentRect(int slide)
    {
        var n = Count;
        if (n <= 0 || slide < 0 || slide >= n) return default;
        var width = (Bounds.Width - Gap * (n - 1)) / n;
        var k = RightToLeft ? n - 1 - slide : slide;
        return new Rect(k * (width + Gap), (Bounds.Height - LineHeight) / 2, Math.Max(0, width), LineHeight);
    }

    /// <summary>The slide whose segment is under <paramref name="x"/> (a gap counts for the nearer one).</summary>
    internal int SlideAt(double x)
    {
        var n = Count;
        if (n <= 0 || Bounds.Width <= 0) return -1;
        var k = (int)Math.Clamp(Math.Floor((x + Gap / 2) / ((Bounds.Width + Gap) / n)), 0, n - 1);
        return RightToLeft ? n - 1 - k : k;
    }

    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    public override void Render(DrawingContext context)
    {
        if (_vm?.Playback is not { } playback) return;
        var fills = playback.Fills();
        for (var i = 0; i < fills.Count; i++)
        {
            var r = SegmentRect(i);
            if (r.Width <= 0) continue;
            context.DrawRectangle(Track, null, r, LineHeight / 2, LineHeight / 2);
            var f = Math.Clamp(fills[i], 0, 1);
            if (f <= 0) continue;
            var w = r.Width * f;
            var filled = RightToLeft ? new Rect(r.Right - w, r.Top, w, r.Height) : new Rect(r.Left, r.Top, w, r.Height);
            context.DrawRectangle(Fill, null, filled, LineHeight / 2, LineHeight / 2);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_vm == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var slide = SlideAt(e.GetPosition(this).X);
        if (slide < 0) return;
        _vm.JumpToSlide(slide);
        InvalidateVisual();
        e.Handled = true;
    }
}
