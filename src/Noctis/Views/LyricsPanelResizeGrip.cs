using System;
using Avalonia.Controls;
using Avalonia.Input;
using Noctis.Models;

namespace Noctis.Views;

/// <summary>
/// Discord 12-08: drag the lyrics side panel's left edge to make it wider or narrower, as the queue
/// drawer's edge (GitHub #147) and the sidebar's (Discord 11-27) do. The panel is pinned to the
/// window's right edge, so pulling the edge left widens it. The width follows the pointer within
/// <see cref="LyricsPanelMetrics"/>'s range and the room the window leaves the page, holds at the
/// stock width for a few pixels (the sidebar's detent) and is saved on release; a double-click
/// puts the stock width back (the queue drawer's reset). The strip fills the gutter between the
/// page and the panel, so it takes no clicks from either.
/// </summary>
internal sealed class LyricsPanelResizeGrip
{
    /// <summary>A dragged width within this of the stock width lands on it.</summary>
    public const double DefaultDetent = 6;

    private readonly Control _grip;
    private readonly Func<double> _width;
    private readonly Func<double> _maxWidth;
    private readonly Action<double> _resize;
    private readonly Action<double> _commit;
    private bool _dragging;
    private bool _changed;
    private double _startX;
    private double _startWidth;

    /// <param name="width">The panel's width as laid out now.</param>
    /// <param name="maxWidth">The widest the window allows now (LyricsPanelMetrics.MaxForHost).</param>
    /// <param name="resize">Lays the panel out at a width at once, mid-drag.</param>
    /// <param name="commit">Saves the width a drag ended at, or the stock one on a double-click.</param>
    public LyricsPanelResizeGrip(Control grip, Func<double> width, Func<double> maxWidth,
        Action<double> resize, Action<double> commit)
    {
        _grip = grip;
        _width = width;
        _maxWidth = maxWidth;
        _resize = resize;
        _commit = commit;
        _grip.PointerPressed += OnPressed;
        _grip.PointerMoved += OnMoved;
        _grip.PointerReleased += OnReleased;
        _grip.PointerCaptureLost += (_, _) => End();
    }

    /// <summary>Whether a drag is in progress (the panel's width transition is off meanwhile).</summary>
    public bool IsDragging => _dragging;

    /// <summary>The width a drag asking for <paramref name="want"/> lays out at: in range, no wider
    /// than <paramref name="max"/>, on whole pixels, and held at the stock width near it.</summary>
    public static double Resized(double want, double max)
    {
        var width = LyricsPanelMetrics.Clamp(Math.Min(want, max));
        return Math.Abs(width - LyricsPanelMetrics.Default) <= DefaultDetent && LyricsPanelMetrics.Default <= max
            ? LyricsPanelMetrics.Default
            : width;
    }

    // Window coordinates: the strip moves with the edge it drags.
    private double X(PointerEventArgs e) => e.GetPosition(TopLevel.GetTopLevel(_grip) ?? (Control)_grip).X;

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        // Touch and pen contact report as the left button too.
        if (!e.GetCurrentPoint(_grip).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            _dragging = false;
            _commit(LyricsPanelMetrics.Default);
            return;
        }
        _dragging = true;
        _changed = false;
        _startX = X(e);
        _startWidth = _width();
        e.Pointer.Capture(_grip);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging) return;
        e.Handled = true;
        var target = Resized(_startWidth - (X(e) - _startX), _maxWidth());
        if (Math.Abs(target - _width()) < 1) return;
        _changed = true;
        _resize(target);
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging) return;
        End();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    /// <summary>Ends a drag and saves the width it left (capture lost included: the width already
    /// changed on screen, so Settings and the disk follow it).</summary>
    private void End()
    {
        if (!_dragging) return;
        _dragging = false;
        if (_changed) _commit(_width());
        _changed = false;
    }
}
