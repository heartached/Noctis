using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using StudioItem = Noctis.ViewModels.LyricsStudioViewModel.StudioItem;
using StudioStatus = Noctis.ViewModels.LyricsStudioViewModel.StudioStatus;

namespace Noctis.Controls;

/// <summary>
/// Lyrics Studio step 2's strip (owner 12-17, design A "One at a time"): one segment per song in its
/// state (checked, timed, waiting, skipped, needs lyrics, being timed), the song on screen taller in the
/// accent; a click opens that song. Drawn by one control, so 40 or 400 songs cost one render, made only
/// when a song's state or the current song changes (never per frame: a run's progress does not redraw
/// it). Segments shrink to <see cref="MinPitch"/>; with more songs than fit, the strip shows the songs
/// around the current one (a window that follows it) and "Song 6 of 400" beside it says where it is.
/// </summary>
public sealed class StudioSongStrip : Control
{
    /// <summary>The narrowest a segment and its gap get (3 px of segment, 2 of gap).</summary>
    internal const double MinPitch = 5;
    private const double RestHeight = 8, HoverHeight = 14, CurrentHeight = 20;

    public static readonly StyledProperty<IList<StudioItem>?> ItemsProperty =
        AvaloniaProperty.Register<StudioSongStrip, IList<StudioItem>?>(nameof(Items));

    public static readonly StyledProperty<StudioItem?> CurrentProperty =
        AvaloniaProperty.Register<StudioSongStrip, StudioItem?>(nameof(Current));

    /// <summary>Run with the song clicked.</summary>
    public static readonly StyledProperty<ICommand?> OpenCommandProperty =
        AvaloniaProperty.Register<StudioSongStrip, ICommand?>(nameof(OpenCommand));

    public IList<StudioItem>? Items { get => GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    public StudioItem? Current { get => GetValue(CurrentProperty); set => SetValue(CurrentProperty, value); }
    public ICommand? OpenCommand { get => GetValue(OpenCommandProperty); set => SetValue(OpenCommandProperty, value); }

    private readonly List<StudioItem> _watched = new();
    private int _hovered = -1;
    /// <summary>How many redraws were asked for (tests: a run's progress must not ask for any).</summary>
    internal int InvalidateCount { get; private set; }

    static StudioSongStrip()
    {
        AffectsRender<StudioSongStrip>(CurrentProperty);
        FocusableProperty.OverrideDefaultValue<StudioSongStrip>(false);
    }

    public StudioSongStrip()
    {
        Height = 26;
        Cursor = new Cursor(StandardCursorType.Hand);
        ActualThemeVariantChanged += (_, _) => Redraw();
        ResourcesChanged += (_, _) => Redraw();
    }

    private void Redraw()
    {
        InvalidateCount++;
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsProperty)
        {
            if (change.OldValue is INotifyCollectionChanged oldList) oldList.CollectionChanged -= OnItemsChanged;
            if (change.NewValue is INotifyCollectionChanged newList && this.IsAttachedToVisualTree()) newList.CollectionChanged += OnItemsChanged;
            Rewatch();
            Redraw();
        }
        else if (change.Property == CurrentProperty) InvalidateCount++;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Items is INotifyCollectionChanged list) list.CollectionChanged += OnItemsChanged;
        Rewatch();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Items is INotifyCollectionChanged list) list.CollectionChanged -= OnItemsChanged;
        Unwatch();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Rewatch();
        Redraw();
    }

    /// <summary>Each song's state redraws the strip; nothing else of a song does.</summary>
    private void Rewatch()
    {
        Unwatch();
        if (!this.IsAttachedToVisualTree() || Items is not { } items) return;
        foreach (var item in items)
        {
            item.PropertyChanged += OnItemPropertyChanged;
            _watched.Add(item);
        }
    }

    private void Unwatch()
    {
        foreach (var item in _watched) item.PropertyChanged -= OnItemPropertyChanged;
        _watched.Clear();
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StudioItem.Status)) Redraw();
    }

    /// <summary>The songs drawn: all of them, or the window around the current one when they do not fit.</summary>
    internal (int Start, int Count, double Pitch, double Gap) Layout(double width)
    {
        var total = Items?.Count ?? 0;
        if (total == 0 || width <= 0) return (0, 0, 0, 0);
        var fit = Math.Max(1, (int)Math.Floor(width / MinPitch));
        var count = Math.Min(total, fit);
        var start = 0;
        if (count < total)
        {
            var current = Current is { } c ? Items!.IndexOf(c) : 0;
            start = Math.Clamp(current - count / 2, 0, total - count);
        }
        var pitch = width / count;
        // Roomy segments get the mockup's 3 px gap; thin ones keep at least 3 px of colour.
        var gap = pitch >= 9 ? 3 : pitch >= 6 ? 2 : 1;
        return (start, count, pitch, gap);
    }

    private int IndexAt(Point p)
    {
        var (start, count, pitch, _) = Layout(Bounds.Width);
        if (count == 0 || p.X < 0 || p.X >= Bounds.Width) return -1;
        return start + Math.Min(count - 1, (int)(p.X / pitch));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Items is not { } items) return;
        var (start, count, pitch, gap) = Layout(Bounds.Width);
        if (count == 0) return;
        var mid = Bounds.Height / 2;
        var brushes = new Dictionary<string, IBrush?>();
        IBrush? Brush(string key)
        {
            if (brushes.TryGetValue(key, out var b)) return b;
            b = this.TryFindResource(key, ActualThemeVariant, out var found) ? found as IBrush : null;
            brushes[key] = b;
            return b;
        }
        for (var k = 0; k < count; k++)
        {
            var i = start + k;
            var item = items[i];
            var current = ReferenceEquals(item, Current);
            var height = current ? CurrentHeight : i == _hovered ? HoverHeight : RestHeight;
            var (key, opacity) = current ? ("AccentColorBrush", 1.0) : Look(item.Status);
            var brush = Brush(key);
            if (brush is null) continue;
            var w = Math.Max(1, pitch - gap);
            var rect = new Rect(k * pitch, mid - height / 2, w, height);
            using (context.PushOpacity(opacity))
                context.DrawRectangle(brush, null, rect, Math.Min(w, height) / 2, Math.Min(w, height) / 2);
        }
    }

    /// <summary>A song's segment: the theme brush for its state, and how strong.</summary>
    internal static (string Key, double Opacity) Look(StudioStatus status) => status switch
    {
        StudioStatus.Checked or StudioStatus.Saved => ("SystemControlForegroundBaseHighBrush", 1),
        StudioStatus.Ready or StudioStatus.Loaded => ("SystemControlForegroundBaseMediumBrush", 1),
        StudioStatus.Skipped => ("SystemControlForegroundBaseMediumLowBrush", 0.5),
        StudioStatus.Working => ("AccentColorBrush", 0.6),
        StudioStatus.NeedsLyrics or StudioStatus.Failed => ("WarningTextBrush", 0.85),
        _ => ("PillFieldBackgroundPointerOver", 1),
    };

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var i = IndexAt(e.GetPosition(this));
        if (i == _hovered) return;
        _hovered = i;
        ToolTip.SetTip(this, i >= 0 && Items is { } items ? $"{items[i].Title} · {items[i].StateText}" : null);
        Redraw();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hovered < 0) return;
        _hovered = -1;
        ToolTip.SetTip(this, null);
        Redraw();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var i = IndexAt(e.GetPosition(this));
        if (i < 0 || Items is not { } items) return;
        var item = items[i];
        if (OpenCommand is { } open && open.CanExecute(item)) open.Execute(item);
        e.Handled = true;
    }
}
