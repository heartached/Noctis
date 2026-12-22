using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Noctis.Helpers;

/// <summary>
/// Arrow keys in a song list (Discord, Luwi 12-17: "Navigating Songs using the arrow keys"):
/// Up / Down move the single selection and scroll it into view, Shift+Up / Down extend it from
/// the anchor a Shift+click spans from, Home / End and Page Up / Down jump, Enter plays the
/// selected song as a double click on its row does. With nothing selected the first press
/// lands on the playing song when the list shows it, else on the first row (the last for Up).
/// One instance per page (Songs, a playlist, an album: an album's discs are one list here);
/// the page hands over its rows by index, so a key held down on a list of thousands reads one
/// or two rows per repeat (no list copy, no walk of the visual tree).
/// <para>
/// Also keeps the selection ring's two looks apart (Discord, Halil 12-17: "the selection border
/// effect should only show up when a second song is selected"): one selected row has the quiet
/// fill only, two or more the fill and the outline. The lists carry <see cref="MultiClass"/>
/// while two or more rows are selected (Styles.axaml).
/// </para>
/// </summary>
public sealed class TrackListKeys<T> where T : class
{
    /// <summary>On the page's lists while two or more rows are selected: the ring's outline.</summary>
    public const string MultiClass = "sel-multi";

    /// <summary>On the page's lists while the selection is one row picked by a plain click
    /// (<see cref="MultiSelectHelper.IsClickPick"/>): with Settings › Highlight Clicked Song off
    /// that row shows no mark (Styles.axaml, the window's quiet-click-select class).</summary>
    public const string ClickClass = "sel-click";

    /// <summary>Room the floating playback island takes at the bottom of a list (RowReveal's inset).</summary>
    public const double BottomInset = 82;

    /// <summary>The page's selection (its rows' keys).</summary>
    public required HashSet<T> Selected { get; init; }

    /// <summary>How many rows the list shows.</summary>
    public required Func<int> Count { get; init; }

    /// <summary>The key of the row at an index (null outside the list).</summary>
    public required Func<int, T?> KeyAt { get; init; }

    /// <summary>The index a key is shown at (-1: not shown). Default: a walk over <see cref="KeyAt"/>;
    /// it only runs when the cursor's last known index no longer holds it.</summary>
    public Func<T, int>? IndexOf { get; init; }

    /// <summary>Whether the row at an index is the playing song's (the first press starts there).</summary>
    public required Func<int, bool> IsPlayingAt { get; init; }

    /// <summary>The anchor Shift+click spans from (the page's own field).</summary>
    public required Func<T?> GetAnchor { get; init; }
    public required Action<T?> SetAnchor { get; init; }

    /// <summary>The realized row containers and the key each shows.</summary>
    public required Func<IEnumerable<ListBoxItem>> Rows { get; init; }
    public required Func<ListBoxItem, T?> KeyOf { get; init; }

    /// <summary>The page's song list(s): they carry <see cref="MultiClass"/>.</summary>
    public required Func<IEnumerable<StyledElement>> Lists { get; init; }

    /// <summary>Scrolls the row at an index into view, clear of the playback island.</summary>
    public required Action<int> BringIntoView { get; init; }

    /// <summary>The height the list shows rows in (Page Up / Down move by about that much).</summary>
    public required Func<double> ViewportHeight { get; init; }

    /// <summary>Plays a row, as a double click on it does.</summary>
    public required Action<T> Play { get; init; }

    /// <summary>The selection changed: the page's bar, view model and <see cref="SyncRing"/>.</summary>
    public required Action Changed { get; init; }

    /// <summary>The page's checkbox mode is on: it owns the keys, these stay out.</summary>
    public Func<bool>? IsSuspended { get; init; }

    /// <summary>The keyboard position: the row the last key moved to, or the last row clicked.</summary>
    public T? Cursor { get; private set; }

    private int _cursorAt = -1;
    private bool? _multi;
    private bool? _click;

    /// <summary>A row was clicked (plain, Ctrl or Shift): the keys go on from it.</summary>
    public void Clicked(T row, int index = -1)
    {
        Cursor = row;
        _cursorAt = index;
    }

    /// <summary>The page shows another list (album swap, page left): forget the position.</summary>
    public void Reset()
    {
        Cursor = null;
        _cursorAt = -1;
    }

    /// <summary>Sets <see cref="MultiClass"/> on the lists from the selection's size. Cheap when
    /// nothing changed: the lists are only touched on a change between one and two rows.</summary>
    public void SyncRing()
    {
        var multi = Selected.Count > 1;
        var click = MultiSelectHelper.IsClickPick(Selected);
        if (_multi == multi && _click == click) return;
        _multi = multi;
        _click = click;
        foreach (var list in Lists())
        {
            list.Classes.Set(MultiClass, multi);
            list.Classes.Set(ClickClass, click);
        }
    }

    /// <summary>A list that was realized after the selection changed (an album's disc) takes the ring's state.</summary>
    public void SyncRing(StyledElement list)
    {
        list.Classes.Set(MultiClass, Selected.Count > 1);
        list.Classes.Set(ClickClass, MultiSelectHelper.IsClickPick(Selected));
    }

    /// <summary>
    /// The keys. True when the key was used: it is then marked handled, so the ListBox's own key
    /// handling (an invisible native selection, a second move) and the window stay out of it.
    /// </summary>
    public bool HandleKey(KeyEventArgs e, Visual view)
    {
        if (e.Handled || IsSuspended?.Invoke() == true || !view.IsEffectivelyVisible) return false;
        var mods = e.KeyModifiers;
        var isMove = e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown;
        if (isMove ? mods is not (KeyModifiers.None or KeyModifiers.Shift) : e.Key != Key.Enter || mods != KeyModifiers.None)
            return false;
        if (KeyBelongsElsewhere(e.Source, e.Key, view)) return false;

        var used = isMove ? Move(e.Key, extend: mods == KeyModifiers.Shift) : PlaySelected();
        if (used) e.Handled = true;
        return used;
    }

    /// <summary>
    /// The key is another control's: a text box, combo box, slider, the rating stars or a menu
    /// (always), a button or switch for Enter (it presses it), or any control reached with the
    /// keyboard (its focus ring shows, as the sidebar after Tab) outside the page. A control
    /// focused by a click (the sidebar entry that opened the page, a pill) gives the arrows to
    /// the list, so they work right after the page opens.
    /// </summary>
    internal static bool KeyBelongsElsewhere(object? source, Key key, Visual view)
    {
        var insidePage = false;
        for (var v = source as Visual; v != null; v = v.GetVisualParent())
        {
            if (v is TextBox or ComboBox or Slider or Noctis.Controls.RatingStars or MenuItem or MenuBase
                or AutoCompleteBox or NumericUpDown or ScrollBar)
                return true;
            if (key == Key.Enter && v is Button or Noctis.Controls.LottieToggle) return true;
            if (ReferenceEquals(v, view)) { insidePage = true; break; }
        }
        // A row of the page's own list may hold the focus (an album row after a click).
        return !insidePage && source is Control c && c.Classes.Contains(":focus-visible");
    }

    private bool Move(Key key, bool extend)
    {
        var count = Count();
        if (count == 0) return false;
        var from = Selected.Count > 0 ? FromIndex() : -1;
        var page = PageRows();
        var target = key switch
        {
            Key.Home => 0,
            Key.End => count - 1,
            Key.Up => from < 0 ? StartIndex(count, count - 1) : from - 1,
            Key.Down => from < 0 ? StartIndex(count, 0) : from + 1,
            Key.PageUp => from < 0 ? StartIndex(count, count - 1) : from - page,
            _ => from < 0 ? StartIndex(count, 0) : from + page,
        };
        target = Math.Clamp(target, 0, count - 1);
        if (KeyAt(target) is not { } row) return false;

        // Keyboard users see where they are, also with Highlight Clicked Song off.
        MultiSelectHelper.ForgetClickPick(Selected);
        if (extend)
        {
            var anchor = GetAnchor();
            var anchorAt = anchor == null ? -1 : Find(anchor, -1);
            if (anchorAt < 0)
            {
                // No anchor in the list: the range starts where the keyboard was (or at the row).
                anchorAt = from >= 0 ? from : target;
                SetAnchor(KeyAt(anchorAt));
            }
            Selected.Clear();
            for (var i = Math.Min(anchorAt, target); i <= Math.Max(anchorAt, target); i++)
                if (KeyAt(i) is { } spanned) Selected.Add(spanned);
        }
        else
        {
            Selected.Clear();
            Selected.Add(row);
            SetAnchor(row);
        }
        Cursor = row;
        _cursorAt = target;
        Repaint();
        Changed();
        BringIntoView(target);
        return true;
    }

    /// <summary>Enter: the keyboard's row when it is selected, else the one selected row.</summary>
    private bool PlaySelected()
    {
        if (Selected.Count == 0) return false;
        T? row = null;
        if (Cursor != null && Selected.Contains(Cursor)) row = Cursor;
        else if (Selected.Count == 1) foreach (var only in Selected) row = only;
        else if (GetAnchor() is { } anchor && Selected.Contains(anchor)) row = anchor;
        if (row == null) return false;
        Play(row);
        return true;
    }

    /// <summary>Where the keys go on from: the cursor, else the anchor, else the first selected row.</summary>
    private int FromIndex()
    {
        if (Cursor != null)
        {
            var at = Find(Cursor, _cursorAt);
            if (at >= 0) return _cursorAt = at;
        }
        if (GetAnchor() is { } anchor && Find(anchor, -1) is >= 0 and var anchorAt) return anchorAt;
        var count = Count();
        for (var i = 0; i < count; i++)
            if (KeyAt(i) is { } k && Selected.Contains(k)) return i;
        return -1;
    }

    private int StartIndex(int count, int fallback)
    {
        for (var i = 0; i < count; i++)
            if (IsPlayingAt(i)) return i;
        return fallback;
    }

    /// <summary>The index of <paramref name="key"/>: <paramref name="hint"/> when it still holds it.</summary>
    private int Find(T key, int hint)
    {
        if (hint >= 0 && hint < Count() && EqualityComparer<T>.Default.Equals(KeyAt(hint), key)) return hint;
        if (IndexOf != null) return IndexOf(key);
        var count = Count();
        for (var i = 0; i < count; i++)
            if (EqualityComparer<T>.Default.Equals(KeyAt(i), key)) return i;
        return -1;
    }

    /// <summary>Rows a Page Up / Down moves: the rows that fit in the list's height, less one.</summary>
    private int PageRows()
    {
        var height = 0.0;
        foreach (var row in Rows())
            if (row.IsVisible && row.Bounds.Height > 0) { height = row.Bounds.Height; break; }
        var viewport = ViewportHeight() - BottomInset;
        return height <= 0 || viewport <= height ? 1 : Math.Max(1, (int)(viewport / height) - 1);
    }

    /// <summary>Paints the realized rows from the selection, at once (a held key must not leave a
    /// trail of fading rings behind it).</summary>
    private void Repaint()
    {
        foreach (var row in Rows())
        {
            var key = KeyOf(row);
            MultiSelectHelper.SetSelectedVisual(row, key != null && Selected.Contains(key), animate: false);
        }
    }

    /// <summary>
    /// Scrolls <paramref name="row"/> (already brought into view by its list) so it also clears
    /// <paramref name="bottomInset"/> at the bottom of <paramref name="viewer"/>; a row above the
    /// top comes down to it. <paramref name="topInset"/>: what stays pinned over the top of the
    /// viewer (the playlist page's folded header and its column names, 12-17e).
    /// </summary>
    public static void KeepClearOfIsland(ScrollViewer viewer, Control row, double bottomInset = BottomInset, double topInset = 0)
    {
        if (viewer.Content is not Visual content || row.TranslatePoint(default, content) is not { } at) return;
        var top = at.Y;
        var bottom = top + row.Bounds.Height;
        var offset = viewer.Offset.Y;
        var visible = Math.Max(row.Bounds.Height, viewer.Viewport.Height - bottomInset - topInset);
        var target = offset;
        if (top < offset + topInset) target = top - topInset;
        else if (bottom > offset + topInset + visible) target = bottom - visible - topInset;
        target = Math.Clamp(target, 0, Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height));
        if (Math.Abs(target - offset) > 0.5) viewer.Offset = new Vector(viewer.Offset.X, target);
    }
}
