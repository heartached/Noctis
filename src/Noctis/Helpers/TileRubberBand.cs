using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Noctis.Helpers;

/// <summary>
/// Rubber-band selection over a grid of tiles (GitHub #226): the Albums page, Favorites since
/// 12-17, and the Artists grid (GitHub #318). A left mouse press on empty space (page margins, the gaps between rows, a
/// tile's own padding) and a drag past <see cref="Threshold"/> draws a translucent accent
/// rectangle; the items it meets become the selection (Ctrl held: added to it). Near the top or
/// bottom edge the grid scrolls on its own. Hits are worked out by data, not by realized tiles
/// (the row grid by row and column index between the band's two ends), so items swept past while
/// scrolling stay selected. Positions are taken in the scroller's content coordinates, so the
/// band's start stays put while it scrolls. Touch and pen presses never start one (they
/// scroll), nor does a press on a cover or caption (that is a click or a file drag) or anything
/// with Shift.
/// </summary>
public sealed class TileRubberBand<T> where T : class
{
    private const double Threshold = 4;
    private const double Edge = 48;

    private sealed record Press(Point Start, Button? PaddingTile, bool Additive);

    private sealed class State
    {
        public required ScrollViewer Scroller;
        public required Visual Content;
        public required Point Start;              // content coordinates
        public required HashSet<T> Base;
        public Func<Visual, Rect, List<T>>? Hits; // null: the row grid
        public required DispatcherTimer Timer;
        public (int Floor, int Ceil) StartRow, StartCol;
    }

    private readonly Control _view;
    private readonly ListBox _rows;
    private readonly Canvas _layer;
    private readonly Border _rect;
    private readonly HashSet<T> _selected;
    private readonly Func<object?, IReadOnlyList<T>?> _itemsOfRow;
    private readonly Action _syncTiles;

    private Press? _press;
    private State? _band;
    private Point _last;

    /// <summary>The class of the tile Buttons whose extents make the grid's rows and columns
    /// (the Artists page's round portraits are "artist-tile", GitHub #318).</summary>
    public string TileClass { get; init; } = "album-tile";

    /// <summary>Whether the page shows a grid a band can sweep. Default: always.</summary>
    public Func<bool>? CanStart { get; init; }

    /// <summary>A second layout with its own scroller and hit test (Masonry), or null while the
    /// row grid is up.</summary>
    public Func<(ScrollViewer Scroller, Func<Visual, Rect, List<T>> Hits)?>? OtherLayout { get; init; }

    /// <param name="rows">The ListBox whose items are rows of album-tile Buttons.</param>
    /// <param name="itemsOfRow">The items of one row object, null for a row that holds none.</param>
    /// <param name="syncTiles">Repaints the realized tiles after the selection changed.</param>
    public TileRubberBand(Control view, ListBox rows, Canvas layer, Border rect, HashSet<T> selected,
        Func<object?, IReadOnlyList<T>?> itemsOfRow, Action syncTiles)
    {
        _view = view;
        _rows = rows;
        _layer = layer;
        _rect = rect;
        _selected = selected;
        _itemsOfRow = itemsOfRow;
        _syncTiles = syncTiles;
        view.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>A press that may become a band. <paramref name="paddingTile"/>: the tile whose
    /// padding was pressed, null beside the tiles.</summary>
    public void Arm(PointerPressedEventArgs e, Button? paddingTile)
    {
        _press = null;
        if (CanStart?.Invoke() == false) return;
        if (e.Pointer.Type != PointerType.Mouse) return;
        if (!e.GetCurrentPoint(_view).Properties.IsLeftButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        if (paddingTile == null && !MultiSelectHelper.HitsNoControl(e.Source, rowsAreLayout: true)) return;
        _press = new Press(e.GetPosition(_view), paddingTile, e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier));
    }

    /// <summary>Drops a pending press and ends a running band (the page goes away).</summary>
    public void Cancel()
    {
        End();
        _press = null;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press) return;
        var pos = e.GetPosition(_view);
        if (_band == null)
        {
            if (!e.GetCurrentPoint(_view).Properties.IsLeftButtonPressed) { _press = null; return; }
            if (Math.Abs(pos.X - press.Start.X) < Threshold && Math.Abs(pos.Y - press.Start.Y) < Threshold) return;
            if (!Start(press, e.Pointer)) { _press = null; return; }
        }
        _last = pos;
        Update();
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _press = null;
        if (_band == null) return;
        _last = e.GetPosition(_view);
        Update();
        End();
        if (ReferenceEquals(e.Pointer.Captured, _view)) e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e) => Cancel();

    private bool Start(Press press, IPointer pointer)
    {
        var other = OtherLayout?.Invoke();
        var sv = other?.Scroller ?? _rows.FindDescendantOfType<ScrollViewer>();
        if (sv?.Content is not Visual content) return false;
        if (_view.TranslatePoint(press.Start, content) is not { } start) return false;

        // The press was on a tile's padding: the drag is the band's, not a file drag.
        if (press.PaddingTile != null) DragFileBehavior.CancelGesture(press.PaddingTile);

        var band = new State
        {
            Scroller = sv,
            Content = content,
            Start = start,
            Base = press.Additive ? new HashSet<T>(_selected) : new HashSet<T>(),
            Hits = other?.Hits,
            Timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) },
        };
        if (band.Hits == null)
        {
            var (rows, cols) = RowGridGeometry(band);
            band.StartRow = Span(rows, start.Y);
            band.StartCol = Span(cols, start.X);
        }
        _band = band;
        pointer.Capture(_view);
        band.Timer.Tick += (_, _) => OnTick();
        band.Timer.Start();
        return true;
    }

    private void End()
    {
        if (_band is not { } band) return;
        _band = null;
        band.Timer.Stop();
        _rect.IsVisible = false;
        if (_selected.Count > 0) _view.Focus();
    }

    /// <summary>Near the top or bottom edge the grid scrolls under the band, faster the
    /// further out the pointer is (up to 30 px a tick).</summary>
    private void OnTick()
    {
        if (_band is not { } band) return;
        var sv = band.Scroller;
        if (_view.TranslatePoint(_last, sv) is not { } p) return;
        var height = sv.Viewport.Height;
        var dy = p.Y < Edge ? -Math.Min(30, (Edge - p.Y) / 2 + 2)
            : p.Y > height - Edge ? Math.Min(30, (p.Y - (height - Edge)) / 2 + 2)
            : 0;
        if (dy == 0) return;
        var max = Math.Max(0, sv.Extent.Height - height);
        var y = Math.Clamp(sv.Offset.Y + dy, 0, max);
        if (Math.Abs(y - sv.Offset.Y) < 0.01) return;
        sv.Offset = new Vector(sv.Offset.X, y);
        // Hits are read after the grid has laid out at the new offset.
        Dispatcher.UIThread.Post(Update, DispatcherPriority.Background);
    }

    private void Update()
    {
        if (_band is not { } band) return;
        var sv = band.Scroller;
        if (_view.TranslatePoint(_last, sv) is not { } inViewport) return;
        // The band's moving end stays inside the visible grid; beyond it the grid scrolls.
        var clamped = new Point(Math.Clamp(inViewport.X, 0, sv.Viewport.Width), Math.Clamp(inViewport.Y, 0, sv.Viewport.Height));
        if (sv.TranslatePoint(clamped, band.Content) is not { } end) return;

        var hits = band.Hits?.Invoke(band.Content, Between(band.Start, end)) ?? RowGridHits(band, end);
        _selected.Clear();
        _selected.UnionWith(band.Base);
        _selected.UnionWith(hits);
        _syncTiles();

        // Draw it: both ends through the content, which carries the scroll offset.
        if (band.Content.TranslatePoint(band.Start, _layer) is { } a && band.Content.TranslatePoint(end, _layer) is { } b)
        {
            var r = Between(a, b);
            Canvas.SetLeft(_rect, r.X);
            Canvas.SetTop(_rect, r.Y);
            _rect.Width = Math.Max(1, r.Width);
            _rect.Height = Math.Max(1, r.Height);
            _rect.IsVisible = true;
        }
    }

    /// <summary>Items of the rows and columns between the band's two ends. The start's row and
    /// column were found when the band began (that row may be scrolled away since); the end is
    /// on screen, so its row is realized.</summary>
    private List<T> RowGridHits(State band, Point end)
    {
        var hits = new List<T>();
        var (rows, cols) = RowGridGeometry(band);
        var endRow = Span(rows, end.Y);
        var endCol = Span(cols, end.X);
        var (r0, r1) = end.Y >= band.Start.Y ? (band.StartRow.Ceil, endRow.Floor) : (endRow.Ceil, band.StartRow.Floor);
        var (c0, c1) = end.X >= band.Start.X ? (band.StartCol.Ceil, endCol.Floor) : (endCol.Ceil, band.StartCol.Floor);
        if (r0 > r1 || c0 > c1) return hits;
        var all = _rows.Items;
        for (var r = Math.Max(0, r0); r <= r1 && r < all.Count; r++)
        {
            if (_itemsOfRow(all[r]) is not { } items) continue;
            for (var c = Math.Max(0, c0); c <= c1 && c < items.Count; c++)
                hits.Add(items[c]);
        }
        return hits;
    }

    /// <summary>The realized rows' vertical extents (a tile row by its tiles, so the gap
    /// between rows is no row) and the columns' horizontal extents, in content coordinates,
    /// each with its index.</summary>
    private (List<(int Index, double From, double To)> Rows, List<(int Index, double From, double To)> Cols) RowGridGeometry(State band)
    {
        var rows = new List<(int, double, double)>();
        var cols = new List<(int, double, double)>();
        foreach (var container in _rows.GetRealizedContainers())
        {
            if (!container.IsVisible) continue;
            var index = _rows.IndexFromContainer(container);
            if (index < 0) continue;
            var tiles = container.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains(TileClass)).ToList();
            if (_itemsOfRow(container.DataContext) != null && tiles.Count > 0)
            {
                double top = double.MaxValue, bottom = double.MinValue;
                var rowCols = new List<(int, double, double)>();
                for (var c = 0; c < tiles.Count; c++)
                {
                    if (tiles[c].TranslatePoint(default, band.Content) is not { } o) continue;
                    top = Math.Min(top, o.Y);
                    bottom = Math.Max(bottom, o.Y + tiles[c].Bounds.Height);
                    rowCols.Add((c, o.X, o.X + tiles[c].Bounds.Width));
                }
                if (top <= bottom) rows.Add((index, top, bottom));
                if (rowCols.Count > cols.Count) cols = rowCols;
            }
            else if (container.TranslatePoint(default, band.Content) is { } o)
            {
                rows.Add((index, o.Y, o.Y + container.Bounds.Height));
            }
        }
        return (rows, cols);
    }

    private static Rect Between(Point a, Point b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    /// <summary>For a coordinate: the last item that starts at or before it (Floor) and the
    /// first that ends at or after it (Ceil). Inside an item both are that item; in a gap they
    /// are the items on either side.</summary>
    private static (int Floor, int Ceil) Span(List<(int Index, double From, double To)> items, double at)
    {
        var floor = -1;
        var ceil = int.MaxValue;
        foreach (var (index, from, to) in items)
        {
            if (from <= at) floor = Math.Max(floor, index);
            if (to >= at) ceil = Math.Min(ceil, index);
        }
        return (floor, ceil);
    }
}
