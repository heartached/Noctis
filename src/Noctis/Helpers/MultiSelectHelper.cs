using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Noctis.Helpers;

/// <summary>
/// Shared Ctrl+Click / Ctrl+A multi-select logic for views.
/// Album tiles get "ctrl-selected" class on the Button.
/// Track rows get "ctrl-selected" class on the ListBoxItem.
/// </summary>
public static class MultiSelectHelper
{
    private const string SelectedClass = "ctrl-selected";

    /// <summary>Set for the duration of a selection change that must land on this frame
    /// (Styles.axaml drops the select-ring transitions under it).</summary>
    private const string InstantClass = "sel-instant";

    /// <summary>
    /// Shows or hides the Ctrl-selection plate on a tile or row container (GitHub #209). A
    /// user action (<paramref name="animate"/> true) eases it in or out; a container that is
    /// being realized or recycled on scroll takes its state at once, or a recycled container
    /// would fade a stale plate out over the album or track it now shows.
    /// </summary>
    public static void SetSelectedVisual(StyledElement element, bool selected, bool animate = true)
    {
        if (element.Classes.Contains(SelectedClass) == selected) return;
        if (animate)
        {
            element.Classes.Set(SelectedClass, selected);
            return;
        }
        element.Classes.Add(InstantClass);
        element.Classes.Set(SelectedClass, selected);
        element.Classes.Remove(InstantClass);
    }

    /// <summary>
    /// A ListBox that only virtualizes ROWS of tiles (Albums grid, Favorites): its rows are
    /// layout and never selected. A press beside the tiles (plain, Shift or Ctrl) reached the
    /// ListBox and selected the whole row (Discord, Halil: "its the whole line everytime");
    /// the tiles keep their own selection.
    /// </summary>
    public static void KeepRowsUnselected(ListBox rows)
    {
        rows.SelectionChanged += (_, _) =>
        {
            if (rows.SelectedItem != null) rows.SelectedItem = null;
        };
    }

    /// <summary>
    /// GitHub #209: a plain left press on empty space beside the tiles or rows clears the
    /// selection, as in the queue. "Empty" means the press hit no control of its own: no
    /// button (tiles, pills, play buttons), no row container, text box, scroll bar or splitter
    /// thumb, so scrolling or using a control keeps the selection. Ctrl / Shift presses never
    /// clear, and neither does a right press (it opens menus that act on the selection).
    /// <paramref name="rowsAreLayout"/>: the album grid's ListBoxItems are rows of tiles, so
    /// the gaps between tiles inside one still count as empty space there.
    /// </summary>
    public static bool IsPlainBackgroundPress(PointerPressedEventArgs e, bool rowsAreLayout = false)
    {
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return false;
        if (e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier) || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            return false;
        return HitsNoControl(e.Source, rowsAreLayout);
    }

    /// <summary>The press source is empty space: no button, row container (unless rows are
    /// layout), text box, scroll bar, splitter thumb, slider, combo box or menu item.</summary>
    public static bool HitsNoControl(object? source, bool rowsAreLayout = false)
    {
        for (var v = source as Visual; v != null; v = v.GetVisualParent())
        {
            if (v is Button or TextBox or Avalonia.Controls.Primitives.ScrollBar
                or Avalonia.Controls.Primitives.Thumb or Slider or ComboBox or MenuItem)
                return false;
            if (v is ListBoxItem && !rowsAreLayout) return false;
        }
        return true;
    }

    /// <summary>The press landed in the tile's padding (the gap around its cover and caption).
    /// With one row height (1.6.9 spacing) a one-line caption leaves room under it inside the
    /// tile: that counts as gap too, so the press is tested against the cover + caption.</summary>
    public static bool IsInTilePadding(Button tile, PointerPressedEventArgs e)
    {
        if (tile.Content is Control content && content.Bounds.Width > 0 && content.Bounds.Height > 0)
        {
            var q = e.GetPosition(content);
            return q.X < 0 || q.Y < 0 || q.X > content.Bounds.Width || q.Y > content.Bounds.Height;
        }
        var p = e.GetPosition(tile);
        var pad = tile.Padding;
        return p.X < pad.Left || p.Y < pad.Top
            || p.X > tile.Bounds.Width - pad.Right || p.Y > tile.Bounds.Height - pad.Bottom;
    }

    /// <summary>
    /// A plain left press on an item of a multi-selection keeps the selection until the button
    /// comes up: a drag that starts from the press carries the whole selection (DragFileBehavior,
    /// Discord 11-23), and a click (no drag) then runs <paramref name="clearOnClick"/>, which the
    /// press itself used to do. Returns true when the press was deferred so; the caller skips
    /// its own plain-press clearing then. Same rule as the playlist page's reorder (GitHub #125).
    /// </summary>
    public static bool DeferPlainPressOnSelection<T>(InputElement view, T data, HashSet<T> selected,
        PointerPressedEventArgs e, System.Action clearOnClick) where T : class
    {
        if (selected.Count < 2 || !selected.Contains(data)) return false;
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed
            || e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier)
            || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            return false;

        var dragsBefore = DragFileBehavior.DragCount;
        void OnReleased(object? sender, PointerReleasedEventArgs r)
        {
            view.RemoveHandler(InputElement.PointerReleasedEvent, OnReleased);
            if (DragFileBehavior.DragCount == dragsBefore) clearOnClick();
        }
        view.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        return true;
    }

    // ── Shift+click ranges (GitHub #226) ──
    //
    // The anchor is the item of the last plain or Ctrl click. A Shift+click selects every
    // item from the anchor to the clicked one in display order, by data, so items between
    // them that are scrolled out of view (unrealized) are selected too. Ctrl+Shift adds the
    // range to the selection; Shift alone replaces it. The anchor stays put, so further
    // Shift+clicks re-span from the same place, as in Explorer.

    /// <summary>A left press with Shift held: extend the selection to the clicked item.</summary>
    public static bool IsRangePress(PointerPressedEventArgs e) =>
        e.GetCurrentPoint(null).Properties.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Shift);

    /// <summary>Selects <paramref name="ordered"/> from <paramref name="anchor"/> to
    /// <paramref name="target"/> (inclusive). Without an anchor in the list the target alone is
    /// selected and becomes the anchor. Returns the anchor to keep.</summary>
    public static T SelectRange<T>(IReadOnlyList<T> ordered, T? anchor, T target, bool additive, HashSet<T> selected) where T : class
    {
        var to = IndexOf(ordered, target);
        if (to < 0) return anchor ?? target;
        var from = anchor == null ? -1 : IndexOf(ordered, anchor);
        if (from < 0) { from = to; anchor = target; }
        if (!additive) selected.Clear();
        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++)
            selected.Add(ordered[i]);
        return anchor!;
    }

    private static int IndexOf<T>(IReadOnlyList<T> list, T item) where T : class
    {
        for (var i = 0; i < list.Count; i++)
            if (ReferenceEquals(list[i], item)) return i;
        return -1;
    }

    /// <summary>
    /// Shift+click on a data-tracked track row: selects the range from the anchor in the list's
    /// display order and repaints the realized rows. Marks the press handled so the ListBox's
    /// own (invisible) range selection and the row's drag gesture stay out of it.
    /// </summary>
    public static T HandleTrackRangeClickByData<T>(IReadOnlyList<T> ordered, T? anchor, T target, PointerPressedEventArgs e,
        HashSet<T> selected, IEnumerable<ListBoxItem> realizedRows) where T : class
    {
        e.Handled = true;
        ForgetClickPick(selected);
        anchor = SelectRange(ordered, anchor, target, e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier), selected);
        foreach (var row in realizedRows)
            SetSelectedVisual(row, row.DataContext is T d && selected.Contains(d));
        return anchor;
    }

    /// <summary>The ListBox's items of type <typeparamref name="T"/> in display order.</summary>
    public static List<T> ItemsOf<T>(ItemsControl list) where T : class =>
        list.ItemsSource is System.Collections.IEnumerable items ? items.OfType<T>().ToList() : new List<T>();

    /// <summary>The ListBox's realized rows (rows a RetainingVirtualizingStackPanel parked are hidden and skipped).</summary>
    public static IEnumerable<ListBoxItem> RealizedRows(Control list) => list.GetVisualDescendants().OfType<ListBoxItem>().Where(r => r.IsVisible);

    /// <summary>
    /// Handles Ctrl+Click on an album-tile Button.
    /// Returns true if the event was consumed (Ctrl was held), false otherwise.
    /// </summary>
    public static bool HandleAlbumTileClick(Button tileButton, PointerPressedEventArgs e, HashSet<Button> selectedTiles)
    {
        // Only act on left-click; ignore right-click so context menus don't clear selection
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
            return false;

        if (!e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
        {
            // Normal left-click — clear all selections
            ClearAlbumSelections(selectedTiles);
            return false;
        }

        // Ctrl+Left-Click — toggle selection
        e.Handled = true;
        if (selectedTiles.Contains(tileButton))
        {
            SetSelectedVisual(tileButton, false);
            selectedTiles.Remove(tileButton);
        }
        else
        {
            SetSelectedVisual(tileButton, true);
            selectedTiles.Add(tileButton);
        }
        return true;
    }

    /// <summary>
    /// Handles Ctrl+A to toggle-select all album-tile Buttons within a container.
    /// If all are already selected, deselects all. Otherwise selects all.
    /// Returns true if the event was consumed.
    /// </summary>
    public static bool HandleAlbumSelectAll(KeyEventArgs e, List<Button> allTiles, HashSet<Button> selectedTiles)
    {
        if (e.Key != Key.A || !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
            return false;

        e.Handled = true;

        // Toggle: if all visible tiles are already selected, deselect all
        if (allTiles.Count > 0 && allTiles.All(t => selectedTiles.Contains(t)))
        {
            ClearAlbumSelections(selectedTiles);
        }
        else
        {
            // Clear stale references first, then select all currently visible tiles
            selectedTiles.Clear();
            foreach (var tile in allTiles)
            {
                SetSelectedVisual(tile, true);
                selectedTiles.Add(tile);
            }
        }
        return true;
    }

    /// <summary>
    /// Clears all Ctrl-selected album tiles.
    /// </summary>
    public static void ClearAlbumSelections(HashSet<Button> selectedTiles)
    {
        foreach (var tile in selectedTiles)
            SetSelectedVisual(tile, false);
        selectedTiles.Clear();
    }

    /// <summary>
    /// Handles Ctrl+Click on a track row within a ListBox.
    /// Returns true if the event was consumed (Ctrl was held), false otherwise.
    /// </summary>
    public static bool HandleTrackRowClick(ListBoxItem item, PointerPressedEventArgs e, HashSet<ListBoxItem> selectedItems)
    {
        // Only act on left-click; ignore right-click so context menus don't clear selection
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
            return false;

        if (!e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
        {
            ClearTrackSelections(selectedItems);
            return false;
        }

        e.Handled = true;
        if (selectedItems.Contains(item))
        {
            SetSelectedVisual(item, false);
            selectedItems.Remove(item);
        }
        else
        {
            SetSelectedVisual(item, true);
            selectedItems.Add(item);
        }
        return true;
    }

    /// <summary>
    /// Handles Ctrl+A to toggle-select all track rows in a ListBox.
    /// If all are already selected, deselects all. Otherwise selects all.
    /// Returns true if the event was consumed.
    /// </summary>
    public static bool HandleTrackSelectAll(KeyEventArgs e, ListBox listBox, HashSet<ListBoxItem> selectedItems)
    {
        if (e.Key != Key.A || !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
            return false;

        e.Handled = true;

        var allItems = new List<ListBoxItem>();
        foreach (var child in listBox.GetVisualDescendants())
        {
            if (child is ListBoxItem item)
                allItems.Add(item);
        }

        // Toggle: if all visible items are already selected, deselect all
        if (allItems.Count > 0 && allItems.All(i => selectedItems.Contains(i)))
        {
            ClearTrackSelections(selectedItems);
        }
        else
        {
            selectedItems.Clear();
            foreach (var item in allItems)
            {
                SetSelectedVisual(item, true);
                selectedItems.Add(item);
            }
        }
        return true;
    }

    /// <summary>
    /// Clears all Ctrl-selected track rows.
    /// </summary>
    public static void ClearTrackSelections(HashSet<ListBoxItem> selectedItems)
    {
        foreach (var item in selectedItems)
            SetSelectedVisual(item, false);
        selectedItems.Clear();
    }

    /// <summary>
    /// Extracts data items of type T from selected album-tile Buttons via DataContext.
    /// </summary>
    public static List<T> GetSelectedData<T>(HashSet<Button> selectedTiles) where T : class
    {
        var result = new List<T>();
        foreach (var tile in selectedTiles)
        {
            if (tile.DataContext is T item)
                result.Add(item);
        }
        return result;
    }

    /// <summary>
    /// Extracts data items of type T from selected ListBoxItems via DataContext.
    /// </summary>
    public static List<T> GetSelectedTrackData<T>(HashSet<ListBoxItem> selectedItems) where T : class
    {
        var result = new List<T>();
        foreach (var item in selectedItems)
        {
            if (item.DataContext is T data)
                result.Add(data);
        }
        return result;
    }

    // ── Data-tracked variants ──
    //
    // The container-tracked variants above suffer a virtualization bug: scrolling
    // recycles ListBoxItems, so a HashSet<ListBoxItem> ends up holding stale
    // references whose DataContext now points at a *different* track. The
    // ctrl-selected visual class then sticks to whatever track happens to
    // recycle into that container.
    //
    // The variants below track selection by the underlying data object (e.g.
    // Track) and re-apply/strip the visual class as containers prepare/clear,
    // so scrolling and tab-switching no longer corrupt the selection.

    /// <summary>
    /// A left press on a track row. A plain press selects that row alone (Discord, Luwi 12-04:
    /// "In Qobuz and Spotify you can select Songs by the first click"); it used to clear the
    /// selection, so a song could only be selected with Ctrl. Ctrl (⌘) toggles the row, and so
    /// does a plain press in checkbox mode (<paramref name="toggle"/>). Returns true when the
    /// press was consumed (a toggle): the ListBox's own selection and the row's drag stay out
    /// of it. A plain press is left to run on, so the ListBox still tracks the row a double
    /// click plays and a drag can start from it. <paramref name="realizedRows"/> are the rows
    /// to repaint when the selection is replaced (all the page's lists; default: this row's).
    /// </summary>
    public static bool HandleTrackRowClickByData<T>(ListBoxItem item, T data, PointerPressedEventArgs e, HashSet<T> selectedData,
        bool toggle = false, IEnumerable<ListBoxItem>? realizedRows = null) where T : class
    {
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
            return false;

        if (!toggle && !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
        {
            SelectOnly(data, selectedData, realizedRows ?? RowsOf(item));
            return false;
        }

        e.Handled = true;
        ForgetClickPick(selectedData);
        if (selectedData.Contains(data))
        {
            selectedData.Remove(data);
            SetSelectedVisual(item, false);
        }
        else
        {
            selectedData.Add(data);
            SetSelectedVisual(item, true);
        }
        return true;
    }

    /// <summary>The selection becomes <paramref name="data"/> alone; <paramref name="realizedRows"/>
    /// are repainted to match.</summary>
    public static void SelectOnly<T>(T data, HashSet<T> selectedData, IEnumerable<ListBoxItem> realizedRows) where T : class
    {
        selectedData.Clear();
        selectedData.Add(data);
        NoteClickPick(selectedData, data);
        foreach (var row in realizedRows)
            SetSelectedVisual(row, ReferenceEquals(row.DataContext, data));
    }

    // ── A row picked by a plain click (Settings › Appearance › Highlight Clicked Song) ──
    //
    // Discord 12-19 (Andre): the row clicked to play a song stays marked while the next one
    // plays. With the setting off that one row shows no mark; a selection built on purpose
    // (Ctrl / Shift, Ctrl+A, the arrow keys, checkbox mode) still does. The pick is remembered
    // per selection set, so a row scrolled out and back (a recycled container) is still known.

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> ClickPicks = new();

    /// <summary>The selection became <paramref name="data"/> alone through a plain click.</summary>
    public static void NoteClickPick<T>(HashSet<T> selectedData, T data) where T : class =>
        ClickPicks.AddOrUpdate(selectedData, data);

    /// <summary>The selection was changed on purpose (Ctrl, Shift, Ctrl+A, the keys).</summary>
    public static void ForgetClickPick(object selectedData) => ClickPicks.Remove(selectedData);

    /// <summary>The selection is one row, picked by a plain click.</summary>
    public static bool IsClickPick<T>(HashSet<T> selectedData) where T : class =>
        selectedData.Count == 1 && ClickPicks.TryGetValue(selectedData, out var pick)
        && pick is T row && selectedData.Contains(row);

    /// <summary>The realized rows of the list that holds <paramref name="item"/>.</summary>
    private static IEnumerable<ListBoxItem> RowsOf(ListBoxItem item) =>
        ItemsControl.ItemsControlFromItemContainer(item) is ListBox listBox
            ? listBox.GetVisualDescendants().OfType<ListBoxItem>()
            : new[] { item };

    /// <summary>
    /// The press landed on one of the row's own controls: a button (heart, "...", the artist /
    /// album / genre links, the artwork's play button) or the rating stars. A plain press there
    /// is that control's, so it leaves the selection as it is: the "..." menu then acts on the
    /// selection the row is part of, and a heart or a link no longer drops it.
    /// </summary>
    public static bool IsRowControlPress(object? source)
    {
        for (var v = source as Visual; v != null; v = v.GetVisualParent())
        {
            if (v is ListBoxItem) return false;
            if (v is Button or Avalonia.Controls.Primitives.ToggleButton or Noctis.Controls.RatingStars) return true;
        }
        return false;
    }

    /// <summary><paramref name="selected"/> in the order of <paramref name="ordered"/> (the list
    /// as shown), so a bulk action (Play Next, Add to Playlist) keeps the list's order rather
    /// than the order the rows were clicked in. Selected items the list no longer shows follow.</summary>
    public static List<T> InListOrder<T>(IEnumerable? ordered, HashSet<T> selected) where T : class
    {
        var result = new List<T>(selected.Count);
        if (selected.Count == 0) return result;
        var seen = new HashSet<T>(ReferenceEqualityComparer.Instance);
        if (ordered != null)
            foreach (var o in ordered)
                if (o is T t && selected.Contains(t) && seen.Add(t))
                    result.Add(t);
        foreach (var t in selected)
            if (seen.Add(t)) result.Add(t);
        return result;
    }

    /// <summary>Ctrl+A toggle for data-tracked track selection.</summary>
    public static bool HandleTrackSelectAllByData<T>(KeyEventArgs e, ListBox listBox, HashSet<T> selectedData) where T : class
    {
        if (e.Key != Key.A || !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
            return false;

        e.Handled = true;
        ForgetClickPick(selectedData);

        if (listBox.ItemsSource is not System.Collections.IEnumerable items) return true;
        var allData = items.OfType<T>().ToList();

        if (allData.Count > 0 && allData.All(d => selectedData.Contains(d)))
        {
            ClearTrackSelectionsByData(selectedData);
            // Strip the class from any currently realized rows.
            foreach (var child in listBox.GetVisualDescendants())
                if (child is ListBoxItem li) SetSelectedVisual(li, false);
        }
        else
        {
            selectedData.Clear();
            foreach (var d in allData) selectedData.Add(d);
            foreach (var child in listBox.GetVisualDescendants())
                if (child is ListBoxItem li) SetSelectedVisual(li, true);
        }
        return true;
    }

    /// <summary>Sync the ctrl-selected class on a container based on whether its
    /// DataContext is in the data selection set. Call from ContainerPrepared so
    /// recycled containers reflect the right state after scroll/rebind.</summary>
    public static void SyncContainerVisual<T>(ListBoxItem item, HashSet<T> selectedData) where T : class
        => SetSelectedVisual(item, item.DataContext is T data && selectedData.Contains(data), animate: false);

    /// <summary>Clear all data-tracked track selections.</summary>
    public static void ClearTrackSelectionsByData<T>(HashSet<T> selectedData) where T : class
    {
        selectedData.Clear();
    }

    /// <summary>Clear data-tracked track selections and strip the ctrl-selected
    /// class from any realized rows in the given ListBox.</summary>
    public static void ClearTrackSelectionsByData<T>(HashSet<T> selectedData, ListBox listBox) where T : class
    {
        selectedData.Clear();
        foreach (var child in listBox.GetVisualDescendants())
            if (child is ListBoxItem li) SetSelectedVisual(li, false);
    }

    // ── Data-tracked album-tile variants ──
    //
    // Album grids virtualize rows (outer ListBox), so scrolling destroys/recycles
    // the tile Buttons. A HashSet<Button> then holds stale references and the
    // ctrl-selected visual is lost when a fresh Button scrolls back in. These
    // variants track selection by the underlying data object (Album/FavoriteItem)
    // and re-apply the visual class from Button.Loaded as tiles are realized, so
    // scrolling no longer drops the selection.

    /// <summary>Toggle Ctrl-selection on an album tile by its data object.
    /// Returns true if Ctrl was held (event consumed). On a plain left-click the
    /// caller should clear the set and strip realized tiles.</summary>
    public static bool HandleAlbumTileClickByData<T>(Button tile, T data, PointerPressedEventArgs e, HashSet<T> selectedData) where T : class
    {
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
            return false;

        if (!e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
            return false;

        e.Handled = true;
        if (selectedData.Contains(data))
        {
            selectedData.Remove(data);
            SetSelectedVisual(tile, false);
        }
        else
        {
            selectedData.Add(data);
            SetSelectedVisual(tile, true);
        }
        return true;
    }

    /// <summary>Ctrl+A toggle for data-tracked album selection over the full item set.</summary>
    public static bool HandleAlbumSelectAllByData<T>(KeyEventArgs e, IEnumerable<T> allData, IEnumerable<Button> realizedTiles, HashSet<T> selectedData) where T : class
    {
        if (e.Key != Key.A || !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
            return false;

        e.Handled = true;

        var all = allData.ToList();
        var tiles = realizedTiles.ToList();
        if (all.Count > 0 && all.All(d => selectedData.Contains(d)))
        {
            selectedData.Clear();
            foreach (var tile in tiles) SetSelectedVisual(tile, false);
        }
        else
        {
            selectedData.Clear();
            foreach (var d in all) selectedData.Add(d);
            foreach (var tile in tiles) SyncAlbumTileVisual(tile, selectedData, animate: true);
        }
        return true;
    }

    /// <summary>Re-apply/strip the ctrl-selected class on a tile based on the data
    /// selection set. Call from Button.Loaded so recycled tiles reflect the right
    /// state after a scroll (no fade there: see <see cref="SetSelectedVisual"/>).</summary>
    public static void SyncAlbumTileVisual<T>(Button tile, HashSet<T> selectedData, bool animate = false) where T : class
        => SetSelectedVisual(tile, tile.DataContext is T data && selectedData.Contains(data), animate);

    /// <summary>Clear all data-tracked album selections and strip the class from realized tiles.</summary>
    public static void ClearAlbumSelectionsByData<T>(HashSet<T> selectedData, IEnumerable<Button> realizedTiles) where T : class
    {
        selectedData.Clear();
        foreach (var tile in realizedTiles) SetSelectedVisual(tile, false);
    }
}
