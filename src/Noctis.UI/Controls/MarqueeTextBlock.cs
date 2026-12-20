using System.Collections;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;

namespace Noctis.Controls;

/// <summary>
/// A self-contained text block that scrolls horizontally when the text overflows
/// its viewport. Used in context menu / flyout headers for long track titles and
/// artist names. Each instance manages its own animation lifecycle via
/// AttachedToVisualTree / DetachedFromVisualTree.
/// </summary>
public class MarqueeTextBlock : UserControl
{
    // ── Global enable switches (set by SettingsViewModel) ──
    public static bool GlobalCoverFlowScrollEnabled { get; set; } = true;
    public static bool GlobalCoverFlowArtistScrollEnabled { get; set; } = true;
    public static bool GlobalCoverFlowAlbumScrollEnabled { get; set; } = true;
    public static bool GlobalLyricsTitleScrollEnabled { get; set; } = true;
    public static bool GlobalLyricsArtistScrollEnabled { get; set; } = true;
    public static bool GlobalMiniPlayerTitleScrollEnabled { get; set; } = true;
    public static bool GlobalMiniPlayerAlbumScrollEnabled { get; set; } = true;

    // The switches above are plain statics with no change notification, so flipping
    // a toggle ON did nothing for already-attached instances until the text or
    // layout next changed. Raised after the settings code rewrites the statics;
    // each attached instance re-evaluates. Instances subscribe in OnAttached and
    // unsubscribe in OnDetached so recycled controls are not kept alive.
    private static event EventHandler? GlobalSettingsChanged;

    public static void NotifyGlobalSettingsChanged() =>
        GlobalSettingsChanged?.Invoke(null, EventArgs.Empty);

    private const double OverflowThreshold = 1.0;
    private const double ScrollSpeed = 30.0;

    /// <summary>Space between the end of the text and the copy that follows it round the
    /// loop, so the viewport is never blank mid-lap: as the tail leaves on the left the
    /// head of the copy is already coming in on the right (user ask 09-17).</summary>
    internal const double LoopGap = 48.0;

    // ── Edge fade ──
    // While the text overflows, the viewport clips it mid-glyph and a sliver of the next
    // letter sits hard against the edge — the "artifact" reported next to the mini player's
    // heart button. The playback bar already ramps its own marquee's edges out for exactly
    // this reason (PlaybackBarView.axaml, 09-14); these are the same two masks for the
    // shared control. Relative stops, so one pair of brushes serves every viewport width:
    // 10% is ~24px on the Bar form's 244px title and ~15px on the Card form's 148px.
    // Frozen: an OpacityMask is read on the render thread and these are shared by every
    // marquee in the app.
    private static readonly IImmutableBrush TrailingFade = BuildFade(fadeLeading: false);
    private static readonly IImmutableBrush BothEndsFade = BuildFade(fadeLeading: true);

    private static IImmutableBrush BuildFade(bool fadeLeading)
    {
        var stops = new GradientStops();
        if (fadeLeading)
        {
            stops.Add(new GradientStop(Colors.Transparent, 0));
            stops.Add(new GradientStop(Colors.White, 0.1));
        }
        else
        {
            stops.Add(new GradientStop(Colors.White, 0));
        }
        stops.Add(new GradientStop(Colors.White, 0.9));
        stops.Add(new GradientStop(Colors.Transparent, 1));

        return (IImmutableBrush)new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = stops,
        }.ToImmutable();
    }

    /// <summary>How long the text rests at its start position between laps. The marquee
    /// does a full loop (out the left edge, back in from the right), lands at the start,
    /// holds for this long, then goes around again.</summary>
    private static readonly TimeSpan RestPause = TimeSpan.FromSeconds(7);

    // ── Styled properties ──

    static MarqueeTextBlock()
    {
        // See CoerceOpacity: the caller's Opacity moves under the edge fade while it is on.
        OpacityProperty.OverrideMetadata<MarqueeTextBlock>(
            new StyledPropertyMetadata<double>(1.0, coerce: CoerceOpacity));
    }

    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, string?>(nameof(Text));

    public new static readonly StyledProperty<double> FontSizeProperty =
        TextBlock.FontSizeProperty.AddOwner<MarqueeTextBlock>();

    public new static readonly StyledProperty<FontWeight> FontWeightProperty =
        TextBlock.FontWeightProperty.AddOwner<MarqueeTextBlock>();

    public new static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextBlock.ForegroundProperty.AddOwner<MarqueeTextBlock>();

    public static readonly StyledProperty<double> MaxDisplayWidthProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, double>(nameof(MaxDisplayWidth), 240);

    public static readonly StyledProperty<bool> IsForArtistProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, bool>(nameof(IsForArtist));

    public static readonly StyledProperty<bool> IsForAlbumProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, bool>(nameof(IsForAlbum));

    public static readonly StyledProperty<bool> IsCoverFlowProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, bool>(nameof(IsCoverFlow));

    public static readonly StyledProperty<bool> IsLyricsPageProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, bool>(nameof(IsLyricsPage));

    public static readonly StyledProperty<bool> IsMiniPlayerProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, bool>(nameof(IsMiniPlayer));

    public static readonly StyledProperty<Control?> InlineContentProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, Control?>(nameof(InlineContent));

    /// <summary>
    /// Items instead of <see cref="Text"/>: shown in a row through <see cref="ItemTemplate"/> and
    /// scrolled like a long title when the row does not fit (Discord 12-08: an album's genres, one
    /// link each, under the cover; ten of them pushed the year and the Lossless badge off the line).
    /// The lap's loop copy is a second row of the same items, built only while it scrolls, so
    /// links stay links (both rows take clicks) and nothing is doubled while the row fits.
    /// </summary>
    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, IEnumerable?>(nameof(ItemsSource));

    public static readonly StyledProperty<IDataTemplate?> ItemTemplateProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, IDataTemplate?>(nameof(ItemTemplate));

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public IDataTemplate? ItemTemplate
    {
        get => GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    /// <summary>The row scrolls now (tests).</summary>
    public bool IsScrolling => _overflow > OverflowThreshold && IsScrollEnabled && _loopShown;

    /// <summary>The items row (tests), else null in text mode.</summary>
    internal ItemsControl? ItemsRow => _items;

    /// <summary>
    /// The marquee takes its text's own direction (<see cref="TextDirection.FirstStrong"/>) rather
    /// than its parent's: the phone in Arabic mirrors its whole layout, and a Latin title's ticker
    /// laid out right to left showed its loop copy's tail beside its own head at rest
    /// ("Cuál … t. DJ Nelson)¿"), the leading "¿" moved to the end, and the lap ran backwards. A
    /// Latin title now scrolls as it does in English, an Arabic one right to left; the parent still
    /// places the marquee (its start edge). Off (the desktop) by default.
    /// </summary>
    public static readonly StyledProperty<bool> FollowsTextDirectionProperty =
        AvaloniaProperty.Register<MarqueeTextBlock, bool>(nameof(FollowsTextDirection));

    public bool FollowsTextDirection
    {
        get => GetValue(FollowsTextDirectionProperty);
        set => SetValue(FollowsTextDirectionProperty, value);
    }

    private void ApplyTextDirection()
    {
        if (FollowsTextDirection && TextDirection.FirstStrong(Text) is { } direction) FlowDirection = direction;
        else ClearValue(FlowDirectionProperty);
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public new double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public new FontWeight FontWeight
    {
        get => GetValue(FontWeightProperty);
        set => SetValue(FontWeightProperty, value);
    }

    public new IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double MaxDisplayWidth
    {
        get => GetValue(MaxDisplayWidthProperty);
        set => SetValue(MaxDisplayWidthProperty, value);
    }

    /// <summary>
    /// When true, uses the artist scroll setting; when false, uses the title scroll setting.
    /// </summary>
    public bool IsForArtist
    {
        get => GetValue(IsForArtistProperty);
        set => SetValue(IsForArtistProperty, value);
    }

    /// <summary>
    /// When true, uses the album scroll setting instead of title/artist settings.
    /// </summary>
    public bool IsForAlbum
    {
        get => GetValue(IsForAlbumProperty);
        set => SetValue(IsForAlbumProperty, value);
    }

    /// <summary>
    /// When true, uses the CoverFlow scroll setting instead of menu settings.
    /// </summary>
    public bool IsCoverFlow
    {
        get => GetValue(IsCoverFlowProperty);
        set => SetValue(IsCoverFlowProperty, value);
    }

    /// <summary>
    /// When true, uses the lyrics page scroll settings instead of menu settings.
    /// </summary>
    public bool IsLyricsPage
    {
        get => GetValue(IsLyricsPageProperty);
        set => SetValue(IsLyricsPageProperty, value);
    }

    /// <summary>
    /// When true, uses the mini player scroll settings instead of menu settings.
    /// Combine with <see cref="IsForAlbum"/> to pick the album vs. title setting.
    /// </summary>
    public bool IsMiniPlayer
    {
        get => GetValue(IsMiniPlayerProperty);
        set => SetValue(IsMiniPlayerProperty, value);
    }

    /// <summary>
    /// Optional inline content (e.g. explicit badge) that scrolls together with the text.
    /// </summary>
    public Control? InlineContent
    {
        get => GetValue(InlineContentProperty);
        set => SetValue(InlineContentProperty, value);
    }

    // ── Internal controls ──

    private readonly Border _viewport;
    private readonly TextBlock _textBlock;
    private readonly TextBlock _loopCopy;
    private readonly StackPanel _contentPanel;
    private readonly TranslateTransform _transform;
    private readonly HostWindowWatch _hostWindow;
    // Items mode (ItemsSource set): the row and its loop copy, made on first use.
    private ItemsControl? _items;
    private ItemsControl? _itemsCopy;
    private bool _loopShown;

    // ── Animation state ──
    // Frame-clock driven (TopLevel.RequestAnimationFrame), NOT a DispatcherTimer: a 16 ms
    // timer defaults to Background priority (starved by any layout/render work) and beats
    // against the ~16.7 ms vsync, so some frames got two steps and some none — visible
    // stutter. Same migration the lyrics scroll and SmoothScrollBehavior already made.

    private bool _isRunning;
    private bool _isFrameQueued;
    // Scrolled-out-of-view gate. A list of these (the mini player's Queue / Search
    // drawers: 100 non-virtualized rows, four in view) had EVERY overflowing title lapping
    // on the frame clock once the rest pause elapsed — a hundred transform writes and a
    // whole-window re-render per frame for rows nobody could see; the drawer scrolled
    // like treacle. A marquee now only laps while it is inside its ScrollViewer's
    // viewport; leaving it stops the lap, and scrolling back in re-arms the rest pause.
    private ScrollViewer? _scroller;
    private bool _waitingForView;
    private long _lastFrameTimestamp;
    private int _lapGeneration;
    // The pending rest-pause timer. A running DispatcherTimer is rooted by the dispatcher and its
    // callback holds this control, so a closed mini player window (its whole tree, ~2.5 MB managed)
    // stayed alive until the 7 s rest ran out: stopped on detach instead (memory harness, 11-14).
    private IDisposable? _lapTimer;
    private double _overflow;
    private double _textWidth;
    private double _viewportWidth;
    private double _offset;
    /// <summary>One lap: text width plus the loop gap, where the copy sits exactly where
    /// the original started.</summary>
    private double _lapDistance;
    // Which fade the viewport is wearing, so a lap does not reassign the same brush 60
    // times a second (the bar's Classes.Set is a no-op when unchanged; this is the same
    // idea for a plain property).
    private bool? _fadesLeadingEdge;

    public MarqueeTextBlock()
    {
        _transform = new TranslateTransform();
        _textBlock = new TextBlock
        {
            MaxLines = 1,
            TextTrimming = TextTrimming.None
        };

        _contentPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            RenderTransform = _transform
        };
        _contentPanel.Children.Add(_textBlock);

        // The loop copy: same text, one gap behind (margin absorbs the panel spacing so
        // its left edge lands at textWidth + LoopGap). Only shown while scrolling.
        _loopCopy = new TextBlock
        {
            MaxLines = 1,
            TextTrimming = TextTrimming.None,
            Margin = new Thickness(LoopGap - 6, 0, 0, 0),
            IsVisible = false,
        };
        _contentPanel.Children.Add(_loopCopy);

        _viewport = new Border
        {
            ClipToBounds = true,
            Child = _contentPanel,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        Content = _viewport;

        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
        _hostWindow = new HostWindowWatch(this, OnHostMinimizedChanged);

        // Overflow is computed from the viewport width, but nothing recomputed it when
        // that width changed — only Text/FontSize/FontWeight/MaxDisplayWidth/InlineContent
        // did. Resizing the window (the lyrics page and mini player size the marquee from
        // the layout) left _overflow stale, so the text either scrolled past the wrong end
        // or stopped scrolling despite now overflowing.
        _viewport.GetObservable(BoundsProperty).Subscribe(new AnonymousObserver(_ => ResetAndRecalc()));
    }

    /// <summary>Minimal IObserver so the control can react to its own bounds changes.</summary>
    private sealed class AnonymousObserver : IObserver<Rect>
    {
        private readonly Action<Rect> _onNext;
        public AnonymousObserver(Action<Rect> onNext) => _onNext = onNext;
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(Rect value) => _onNext(value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == TextProperty)
        {
            _textBlock.Text = Text;
            _loopCopy.Text = Text;
            ApplyTextDirection();
            ResetAndRecalc();
        }
        else if (change.Property == FollowsTextDirectionProperty)
        {
            ApplyTextDirection();
            ResetAndRecalc();
        }
        else if (change.Property == FontSizeProperty)
        {
            _textBlock.FontSize = FontSize;
            _loopCopy.FontSize = FontSize;
            ResetAndRecalc();
        }
        else if (change.Property == FontWeightProperty)
        {
            _textBlock.FontWeight = FontWeight;
            _loopCopy.FontWeight = FontWeight;
            ResetAndRecalc();
        }
        else if (change.Property == ForegroundProperty)
        {
            _textBlock.Foreground = Foreground;
            _loopCopy.Foreground = Foreground;
        }
        else if (change.Property == MaxDisplayWidthProperty)
        {
            _viewport.MaxWidth = MaxDisplayWidth;
            ResetAndRecalc();
        }
        else if (change.Property == ItemsSourceProperty || change.Property == ItemTemplateProperty)
        {
            ApplyItems();
            ResetAndRecalc();
        }
        else if (change.Property == InlineContentProperty)
        {
            if (change.OldValue is Control old)
                _contentPanel.Children.Remove(old);
            if (change.NewValue is Control newCtrl)
                _contentPanel.Children.Insert(_contentPanel.Children.IndexOf(_loopCopy), newCtrl);
            ResetAndRecalc();
        }
    }

    private bool IsItemsMode => _items != null && ItemsSource != null;

    private static ItemsControl NewItemsRow() => new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal }),
    };

    /// <summary>Items mode: the row in place of the text, its copy in place of the text's copy.</summary>
    private void ApplyItems()
    {
        if (ItemsSource == null && _items == null) return;
        if (_items == null)
        {
            _items = NewItemsRow();
            _itemsCopy = NewItemsRow();
            _itemsCopy.Margin = _loopCopy.Margin;
            _itemsCopy.IsVisible = false;
            _contentPanel.Children.Insert(0, _items);
            _contentPanel.Children.Add(_itemsCopy);
        }
        _items.ItemTemplate = ItemTemplate;
        _itemsCopy!.ItemTemplate = ItemTemplate;
        _items.ItemsSource = ItemsSource;
        var itemsMode = ItemsSource != null;
        _items.IsVisible = itemsMode;
        _textBlock.IsVisible = !itemsMode;
        ShowLoopCopy(false);
    }

    /// <summary>The loop copy shows only while the content scrolls. Items mode builds its copy's
    /// rows only then (a hidden copy of links would still be found by automation and tests).</summary>
    private void ShowLoopCopy(bool shown)
    {
        _loopShown = shown;
        if (IsItemsMode)
        {
            _loopCopy.IsVisible = false;
            _itemsCopy!.ItemsSource = shown ? ItemsSource : null;
            _itemsCopy.IsVisible = shown;
        }
        else
        {
            _loopCopy.IsVisible = shown;
            if (_itemsCopy != null)
            {
                _itemsCopy.ItemsSource = null;
                _itemsCopy.IsVisible = false;
            }
        }
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _viewport.MaxWidth = MaxDisplayWidth;
        _textBlock.Text = Text;
        _textBlock.FontSize = FontSize;
        _textBlock.FontWeight = FontWeight;
        _textBlock.Foreground = Foreground;
        _loopCopy.Text = Text;
        _loopCopy.FontSize = FontSize;
        _loopCopy.FontWeight = FontWeight;
        _loopCopy.Foreground = Foreground;

        GlobalSettingsChanged += OnGlobalSettingsChanged;
        _scroller = this.FindAncestorOfType<ScrollViewer>();
        if (_scroller != null)
            _scroller.ScrollChanged += OnHostScrollChanged;

        // Back with the fade still on (moved in the tree): its new ancestors.
        SyncAncestorOpacity();

        // Schedule measurement after layout
        Dispatcher.UIThread.Post(RecalcAndStart, DispatcherPriority.Render);
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        UnwatchCover();
        // Lets go of every ancestor watched and parent asked.
        SyncAncestorOpacity(attached: false);
        GlobalSettingsChanged -= OnGlobalSettingsChanged;
        if (_scroller != null)
            _scroller.ScrollChanged -= OnHostScrollChanged;
        _scroller = null;
        _waitingForView = false;
        StopScrolling();
    }

    /// <summary>True when no part of this control is scrolled out of its ScrollViewer's
    /// viewport (always true outside a ScrollViewer).</summary>
    private bool IsInView()
    {
        if (_scroller == null) return true;
        var origin = this.TranslatePoint(new Point(0, 0), _scroller);
        if (origin is null) return true;
        var mine = new Rect(origin.Value, Bounds.Size);
        return mine.Intersects(new Rect(_scroller.Bounds.Size));
    }

    private void OnHostScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_isRunning)
        {
            if (!IsInView()) ParkOutOfView();
        }
        else if (_waitingForView && IsInView())
        {
            _waitingForView = false;
            ScheduleNextLap();
        }
    }

    /// <summary>Stop the lap at the start position and wait for the row to scroll back in.</summary>
    private void ParkOutOfView()
    {
        StopScrolling();
        _offset = 0;
        _transform.X = 0;
        ApplyEdgeFade(false);
        _waitingForView = true;
    }

    /// <summary>Ramps the clipped edges out. <paramref name="fadeLeading"/> is true once the
    /// text has travelled left, so its head is cut by the near edge as well. Pass null to
    /// go back to crisp edges — the static path ellipsizes inside the viewport and never
    /// cuts a glyph, so fading there would only wash out the "…".</summary>
    private void ApplyEdgeFade(bool? fadeLeading)
    {
        if (_fadesLeadingEdge == fadeLeading) return;
        _fadesLeadingEdge = fadeLeading;
        _viewport.OpacityMask = fadeLeading switch
        {
            null => null,
            false => TrailingFade,
            true => BothEndsFade,
        };
        SyncMaskedOpacity();
    }

    /// <summary>
    /// An Opacity on a visual that carries an OpacityMask below it is applied twice by the
    /// renderer: a scrolling title at Opacity 0.5 drew at ~0.25 (measured with real Skia, 12-13;
    /// the album page's genres hit the same and moved their 0.5 onto the items). While the fade
    /// is on, the caller's Opacity is coerced to 1 here and drawn by the moving text instead,
    /// under the mask, where it counts once; with the fade off it is the control's again.
    /// </summary>
    private static double CoerceOpacity(AvaloniaObject o, double requested)
    {
        if (o is not MarqueeTextBlock m) return requested;
        var masked = m._viewport?.OpacityMask != null && requested < 1;
        if (m._contentPanel != null) m._contentPanel.Opacity = masked ? requested : 1;
        return masked ? 1 : requested;
    }

    private void SyncMaskedOpacity()
    {
        CoerceValue(OpacityProperty);
        SyncAncestorOpacity();
    }

    // ── Translucent ancestors under the edge fade ──
    // The same doubling hits an Opacity set on an ANCESTOR (the Cover Flow page's link button at
    // 0.7 on hover, a row dimmed as a whole): Skia multiplies a plain Opacity into every paint
    // below it, the mask's included, so the masked text came out at the square of it. Avalonia
    // draws a visual's Opacity as a layer instead (counted once, the mask inside it at full
    // strength) when the visual's PARENT asks for full opacity handling (PressOpacity on the
    // phone measured the same). So while the fade is on, the parent of each translucent ancestor
    // asks for it, and is put back to its own setting once the fade is off or the marquee leaves.
    private readonly List<Visual> _watchedAncestors = new();
    private readonly HashSet<Visual> _groupingParents = new();
    private static readonly Dictionary<Visual, (int Count, bool? Own)> GroupedParents = new();

    /// <summary>Tests: the parents asked to draw their translucent child as a layer right now.</summary>
    internal IReadOnlyCollection<Visual> GroupingParents => _groupingParents;

    private void SyncAncestorOpacity(bool attached = true)
    {
        var masked = attached && _viewport?.OpacityMask != null && VisualRoot != null;
        if (masked && _watchedAncestors.Count == 0)
        {
            foreach (var ancestor in this.GetVisualAncestors())
            {
                ancestor.PropertyChanged += OnAncestorPropertyChanged;
                _watchedAncestors.Add(ancestor);
            }
        }
        else if (!masked && _watchedAncestors.Count > 0)
        {
            foreach (var ancestor in _watchedAncestors) ancestor.PropertyChanged -= OnAncestorPropertyChanged;
            _watchedAncestors.Clear();
        }

        HashSet<Visual>? wanted = null;
        foreach (var ancestor in _watchedAncestors)
            if (ancestor.Opacity < 1 && ancestor.GetVisualParent() is { } parent)
                (wanted ??= new HashSet<Visual>()).Add(parent);

        if (_groupingParents.Count > 0)
            foreach (var parent in _groupingParents.ToArray())
                if (wanted == null || !wanted.Contains(parent))
                {
                    _groupingParents.Remove(parent);
                    ReleaseGrouping(parent);
                }
        if (wanted != null)
            foreach (var parent in wanted)
                if (_groupingParents.Add(parent))
                    EngageGrouping(parent);
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == OpacityProperty) SyncAncestorOpacity();
    }

    private static void EngageGrouping(Visual parent)
    {
        var (count, own) = GroupedParents.TryGetValue(parent, out var held)
            ? held
            : (0, RenderOptions.GetRequiresFullOpacityHandling(parent));
        GroupedParents[parent] = (count + 1, own);
        if (count == 0) RenderOptions.SetRequiresFullOpacityHandling(parent, true);
    }

    private static void ReleaseGrouping(Visual parent)
    {
        if (!GroupedParents.TryGetValue(parent, out var held)) return;
        if (held.Count > 1)
        {
            GroupedParents[parent] = (held.Count - 1, held.Own);
            return;
        }
        GroupedParents.Remove(parent);
        RenderOptions.SetRequiresFullOpacityHandling(parent, held.Own);
    }

    private void OnGlobalSettingsChanged(object? sender, EventArgs e) => ResetAndRecalc();

    /// <summary>Minimized: stop the lap (and any pending rest) back at the start. Restored:
    /// start over from the rest pause, exactly as after a text change.</summary>
    private void OnHostMinimizedChanged()
    {
        if (_hostWindow.IsMinimized)
        {
            StopScrolling();
            _offset = 0;
            _transform.X = 0;
            if (_fadesLeadingEdge == true) ApplyEdgeFade(false);
        }
        else
        {
            ResetAndRecalc();
        }
    }

    private bool IsScrollEnabled => IsLyricsPage
        ? (IsForArtist ? GlobalLyricsArtistScrollEnabled : GlobalLyricsTitleScrollEnabled)
        : IsMiniPlayer
        ? (IsForAlbum ? GlobalMiniPlayerAlbumScrollEnabled : GlobalMiniPlayerTitleScrollEnabled)
        : IsCoverFlow
            ? (IsForAlbum ? GlobalCoverFlowAlbumScrollEnabled
                : IsForArtist ? GlobalCoverFlowArtistScrollEnabled
                : GlobalCoverFlowScrollEnabled)
            : true;

    private void ResetAndRecalc()
    {
        StopScrolling();
        _offset = 0;
        _transform.X = 0;

        if (VisualRoot != null)
            Dispatcher.UIThread.Post(RecalcAndStart, DispatcherPriority.Render);
    }

    private void RecalcAndStart()
    {
        if (VisualRoot == null) return;

        var viewportWidth = _viewport.Bounds.Width;
        if (viewportWidth <= 0)
            viewportWidth = MaxDisplayWidth;

        var textWidth = MeasureTextWidth();
        if (textWidth <= 0)
        {
            // Items mode with nothing to show: no copy left over from a longer row.
            if (IsItemsMode) ShowLoopCopy(false);
            return;
        }

        _textWidth = textWidth;
        _viewportWidth = viewportWidth;
        _overflow = Math.Max(0, textWidth - viewportWidth);

        if (_overflow <= OverflowThreshold || !IsScrollEnabled)
        {
            if (IsItemsMode)
            {
                // Items cannot end in "…": a row that does not fit (scrolling off) is cut at the
                // edge, and the edge fades out the way a scrolling one does.
                ShowLoopCopy(false);
                ApplyEdgeFade(_overflow > OverflowThreshold ? false : null);
                return;
            }
            // Static: apply trimming when overflow but scroll disabled
            _textBlock.TextTrimming = _overflow > OverflowThreshold
                ? TextTrimming.CharacterEllipsis
                : TextTrimming.None;
            var staticWidth = Math.Max(0, viewportWidth - InlineContentRoom());
            _textBlock.Width = _overflow > OverflowThreshold ? staticWidth : double.NaN;
            ShowLoopCopy(false);
            ApplyEdgeFade(null);
            return;
        }

        // Scrolling mode: no trimming, natural width, loop copy one gap behind
        _textBlock.TextTrimming = TextTrimming.None;
        _textBlock.Width = double.NaN;
        ShowLoopCopy(true);
        _lapDistance = textWidth + LoopGap;

        _offset = 0;
        _transform.X = 0;
        ApplyEdgeFade(false);
        ScheduleNextLap();
    }

    /// <summary>Rest at the start position, then start the next lap. A one-shot timer
    /// rather than idling on the frame clock: re-requesting animation frames through a
    /// 7-second hold would force continuous renders doing nothing.</summary>
    private void ScheduleNextLap()
    {
        var generation = ++_lapGeneration;
        _lapTimer?.Dispose();
        _lapTimer = DispatcherTimer.RunOnce(() =>
        {
            if (generation == _lapGeneration && VisualRoot != null)
                StartScrolling();
        }, RestPause);
    }

    private void StartScrolling()
    {
        if (_isRunning || VisualRoot == null) return;
        // Minimized: no lap and no re-check; restoring the window re-arms it.
        if (_hostWindow.IsMinimized) return;
        if (!IsEffectivelyVisible)
        {
            // Hidden by an ancestor (the mini player keeps every form attached and hides
            // the inactive ones): scrolling would pump frames for text nobody can see.
            // Check back after another rest instead; a form shown again resumes within one.
            ScheduleNextLap();
            return;
        }
        if (!IsInView())
        {
            _waitingForView = true;
            return;
        }
        _waitingForView = false;
        _isRunning = true;
        _lastFrameTimestamp = Stopwatch.GetTimestamp();
        QueueNextFrame();
    }

    private bool _watchingCover;

    private void WatchCover()
    {
        if (_watchingCover) return;
        _watchingCover = true;
        SheetCover.Changed += OnSheetCoverChanged;
    }

    private void UnwatchCover()
    {
        if (!_watchingCover) return;
        _watchingCover = false;
        SheetCover.Changed -= OnSheetCoverChanged;
    }

    private void OnSheetCoverChanged(object? sender, EventArgs e)
    {
        if (SheetCover.IsCovered(this)) return;
        UnwatchCover();
        // Resume the lap mid-way, from the offset it held.
        if (_isRunning || VisualRoot == null || !IsScrollEnabled || _overflow <= OverflowThreshold) return;
        _isRunning = true;
        _lastFrameTimestamp = Stopwatch.GetTimestamp();
        QueueNextFrame();
    }

    private void StopScrolling()
    {
        _isRunning = false;
        _lapGeneration++; // cancels any pending between-laps resume
        _lapTimer?.Dispose();
        _lapTimer = null;
    }

    private void QueueNextFrame()
    {
        if (!_isRunning || _isFrameQueued) return;
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            StopScrolling();
            return;
        }
        _isFrameQueued = true;
        topLevel.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan frameTime)
    {
        _isFrameQueued = false;
        if (!_isRunning) return;

        // Owner 11-30: under the Settings sheet's still copy the text holds where it is (no
        // reset: the copy shows it there) and carries on from there once the copy comes down.
        if (SheetCover.IsCovered(this))
        {
            StopScrolling();
            WatchCover();
            return;
        }

        if (!IsScrollEnabled || _overflow <= OverflowThreshold || VisualRoot == null)
        {
            StopScrolling();
            ResetAndRecalc();
            return;
        }
        if (!IsInView())
        {
            ParkOutOfView();
            return;
        }
        if (!IsEffectivelyVisible)
        {
            StopScrolling();
            _offset = 0;
            _transform.X = 0;
            ApplyEdgeFade(false);
            ScheduleNextLap();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        // Real elapsed time, clamped so a stalled UI thread can't produce one giant jump.
        var elapsedSeconds = Math.Min((now - _lastFrameTimestamp) / (double)Stopwatch.Frequency, 0.1);
        _lastFrameTimestamp = now;
        if (elapsedSeconds <= 0)
        {
            QueueNextFrame();
            return;
        }

        // Ticker marquee, no bounce and no blank: the text travels left with its loop copy
        // one gap behind, so the copy's head is already inside the viewport as the tail
        // leaves. When the copy reaches the start position the lap is over — snapping the
        // offset back to zero puts the original exactly where the copy was, invisibly.
        var next = _offset - ScrollSpeed * elapsedSeconds;

        if (next <= -_lapDistance)
        {
            _offset = 0;
            _transform.X = 0;
            ApplyEdgeFade(false);
            StopScrolling();
            ScheduleNextLap();
            return;
        }

        _offset = next;
        _transform.X = next;
        // Once the text has moved left its head is cut by the near edge too, so that one
        // ramps out as well.
        ApplyEdgeFade(next < -0.5);
        QueueNextFrame();
    }

    private double MeasureTextWidth()
    {
        if (IsItemsMode)
        {
            // The row's natural width: what the horizontal content panel gives it anyway.
            if (!_items!.IsMeasureValid) _items.Measure(Size.Infinity);
            return _items.DesiredSize.Width;
        }

        var text = _textBlock.Text;
        if (string.IsNullOrWhiteSpace(text)) return 0;

        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            _textBlock.FlowDirection,
            new Typeface(
                _textBlock.FontFamily,
                _textBlock.FontStyle,
                _textBlock.FontWeight,
                _textBlock.FontStretch),
            _textBlock.FontSize,
            Brushes.Transparent);

        var width = formatted.WidthIncludingTrailingWhitespace;

        // Include inline content width + spacing when present and visible
        width += InlineContentRoom();

        return width;
    }

    /// <summary>
    /// What the inline content (the E badge) adds to the row after the text: the panel's gap,
    /// its width and its own margin; 0 when there is none or it is hidden. The margin counts:
    /// 12-20, a badge with a -2 px margin (the Cover Flow titles, to sit the Albums tile's 4 px
    /// after the text) made the text measure 2 px wider than it was drawn, over the overflow
    /// threshold, so a title that fit "overflowed", showed its loop copy, changed the viewport
    /// and was recalculated for ever (the window took no input while it laid itself out).
    /// </summary>
    private double InlineContentRoom() =>
        InlineContent is { IsVisible: true, Bounds.Width: > 0 } ic
            ? Math.Max(0, _contentPanel.Spacing + ic.Bounds.Width + ic.Margin.Left + ic.Margin.Right)
            : 0;
}
