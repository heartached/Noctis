using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Noctis.Models;

namespace Noctis.Helpers;

/// <summary>
/// Checkbox mode of a song list (Discord, Mapletic 12-05: "Add Checkbox"). "Select" in a row's
/// menu starts it with that row checked; checkboxes show at the start of the rows only while
/// it is on (the <see cref="HostClass"/> class on the list turns them on, Styles.axaml). The
/// checked rows ARE the page's selection: this class only adds the mode, a keyboard cursor and
/// the keys. Up / Down move the cursor, Space checks or unchecks its row, Enter (Done) and Esc
/// end the mode and clear the checks. A plain click checks or unchecks a row (the page asks
/// <see cref="IsOn"/>). Nothing here runs per row while the mode is off.
/// </summary>
public sealed class TrackCheckMode : TrackCheckMode<Track>
{
    /// <param name="lists">The page's song list(s) (an album has one per disc); they carry <see cref="TrackCheckMode{T}.HostClass"/>.</param>
    /// <param name="selected">The page's selection.</param>
    /// <param name="ordered">The rows' songs in list order.</param>
    /// <param name="rows">The realized row containers.</param>
    /// <param name="bringIntoView">Scrolls a song's row into view (the cursor moved to it).</param>
    /// <param name="changed">The selection or the mode changed: repaint the bar.</param>
    public TrackCheckMode(Func<IEnumerable<StyledElement>> lists, HashSet<Track> selected, Func<IReadOnlyList<Track>> ordered,
        Func<IEnumerable<ListBoxItem>> rows, Action<Track> bringIntoView, Action changed)
        : base(lists, selected, ordered, rows, row => row.DataContext as Track, bringIntoView, changed)
    {
    }
}

/// <summary>
/// <see cref="TrackCheckMode"/> over any row key: a song list's rows are its songs (Track), but a
/// playlist can list a song twice, so its page keys a row by the place (PlaylistRow).
/// </summary>
public class TrackCheckMode<T> where T : class
{
    /// <summary>On the list while the mode is on: shows the rows' checkboxes.</summary>
    public const string HostClass = "check-mode";

    /// <summary>On the row the keyboard cursor is on.</summary>
    public const string CursorClass = "check-cursor";

    /// <summary>How far the rows' content moves right for the checkboxes (Styles.axaml,
    /// ".check-mode ... PART_ContentPresenter"); a page's column headers move with them.</summary>
    public const double RowInset = 36;

    /// <summary>A column header's margin: <paramref name="normal"/>, moved over by
    /// <see cref="RowInset"/> while the mode is on, so each header stays over its cells.</summary>
    public Thickness HeaderMargin(Thickness normal) =>
        IsOn ? new Thickness(normal.Left + RowInset, normal.Top, normal.Right, normal.Bottom) : normal;

    private readonly Func<IEnumerable<StyledElement>> _lists;
    private readonly HashSet<T> _selected;
    private readonly Func<IReadOnlyList<T>> _ordered;
    private readonly Func<IEnumerable<ListBoxItem>> _rows;
    private readonly Func<ListBoxItem, T?> _keyOf;
    private readonly Action<T> _bringIntoView;
    private readonly Action _changed;

    /// <param name="keyOf">The row key a realized container shows.</param>
    public TrackCheckMode(Func<IEnumerable<StyledElement>> lists, HashSet<T> selected, Func<IReadOnlyList<T>> ordered,
        Func<IEnumerable<ListBoxItem>> rows, Func<ListBoxItem, T?> keyOf, Action<T> bringIntoView, Action changed)
    {
        _lists = lists;
        _selected = selected;
        _ordered = ordered;
        _rows = rows;
        _keyOf = keyOf;
        _bringIntoView = bringIntoView;
        _changed = changed;
    }

    public bool IsOn { get; private set; }

    /// <summary>The row Up / Down / Space act on.</summary>
    public T? Cursor { get; private set; }

    /// <summary>Starts the mode with <paramref name="row"/> checked. A selection the row is
    /// part of stays checked; any other selection is replaced by the row.</summary>
    public void Start(T row)
    {
        if (!_selected.Contains(row))
        {
            _selected.Clear();
            _selected.Add(row);
        }
        IsOn = true;
        foreach (var list in _lists()) list.Classes.Add(HostClass);
        Cursor = row;
        Repaint();
        _changed();
    }

    /// <summary>Ends the mode (Done, Enter, Esc, or an action of the bar) and clears the checks.</summary>
    public void End()
    {
        if (!IsOn) return;
        IsOn = false;
        Cursor = null;
        foreach (var list in _lists()) list.Classes.Remove(HostClass);
        _selected.Clear();
        Repaint();
        _changed();
    }

    /// <summary>Checks or unchecks <paramref name="row"/>; the cursor follows it.</summary>
    public void Toggle(T row)
    {
        if (!_selected.Remove(row)) _selected.Add(row);
        Cursor = row;
        Repaint();
        _changed();
    }

    /// <summary>A click (or a range) changed the checks: the cursor follows the clicked row.</summary>
    public void Clicked(T row)
    {
        if (!IsOn) return;
        Cursor = row;
        Repaint();
    }

    /// <summary>The mode's keys. True when the key was used (it is then marked handled, so
    /// Space does not also play or pause and the list does not move its own selection).</summary>
    public bool HandleKey(KeyEventArgs e)
    {
        if (!IsOn || e.KeyModifiers != KeyModifiers.None) return false;
        switch (e.Key)
        {
            case Key.Up:
                Move(-1);
                break;
            case Key.Down:
                Move(+1);
                break;
            case Key.Space:
                if (Cursor != null) Toggle(Cursor);
                break;
            case Key.Enter:
            case Key.Escape:
                End();
                break;
            default:
                return false;
        }
        e.Handled = true;
        return true;
    }

    private void Move(int delta)
    {
        var ordered = _ordered();
        if (ordered.Count == 0) return;
        var at = -1;
        if (Cursor != null)
            for (var i = 0; i < ordered.Count; i++)
                if (EqualityComparer<T>.Default.Equals(ordered[i], Cursor)) { at = i; break; }
        var next = at < 0 ? 0 : Math.Clamp(at + delta, 0, ordered.Count - 1);
        Cursor = ordered[next];
        _bringIntoView(Cursor);
        Repaint();
    }

    /// <summary>Repaints the realized rows: the check (the selection plate) and the cursor.</summary>
    public void Repaint()
    {
        foreach (var row in _rows())
        {
            var key = _keyOf(row);
            MultiSelectHelper.SetSelectedVisual(row, key != null && _selected.Contains(key));
            SyncCursor(row, key);
        }
    }

    /// <summary>A row was realized or recycled: give it the cursor's mark, or take it away.
    /// With the mode off only a row that still carries the mark is touched.</summary>
    public void SyncCursor(ListBoxItem row) => SyncCursor(row, _keyOf(row));

    /// <summary><see cref="SyncCursor(ListBoxItem)"/> with the row's key given (a container being
    /// prepared does not know its index yet).</summary>
    public void SyncCursor(ListBoxItem row, T? key)
    {
        var on = IsOn && Cursor != null && key != null && EqualityComparer<T>.Default.Equals(key, Cursor);
        if (on || row.Classes.Contains(CursorClass))
            row.Classes.Set(CursorClass, on);
    }

    /// <summary>The list was refilled with new row objects: the cursor follows its row (null: gone).</summary>
    public void Remap(Func<T, T?> map)
    {
        if (Cursor != null) Cursor = map(Cursor);
    }
}

/// <summary>Gives the keyboard to a control when a menu item hands over to it.</summary>
public static class MenuFocus
{
    /// <summary>
    /// A menu item started something keyboard driven (checkbox mode's Up / Down / Space). The
    /// menu holds the keyboard focus until it closes, and its close runs after the pop-out
    /// motion: keys pressed meanwhile, or after it (the focus stayed with the closed menu),
    /// reached nothing. The menu closes at once and <paramref name="target"/> takes the focus.
    /// </summary>
    public static void FocusAfterClose(ContextMenu? menu, InputElement? target)
    {
        if (menu != null) MenuOpenAnimation.CloseNow(menu);
        if (target == null) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => target.Focus(), Avalonia.Threading.DispatcherPriority.Input);
    }
}
