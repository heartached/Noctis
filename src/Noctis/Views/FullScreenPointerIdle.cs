using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;

namespace Noctis.Views;

/// <summary>
/// Discord 12-08: in full screen the mouse pointer hides after about 3 s without movement on the
/// lyrics page and in Cover Flow (Settings > Lyrics > "Hide the Mouse Pointer in Full Screen", on
/// by default), like a video player, and comes back at once on any move, button or wheel.
/// <para>It stays while a menu, flyout, drop-down or tooltip is open, while a mouse button is held
/// (a drag), while a text box has focus, and while it rests on the controls rather than on the
/// page: anywhere outside the page (sidebar, bars, the full-screen window buttons) or on a part of
/// the page marked <see cref="KeepsPointerProperty"/> (the player island, the Audio / Video switch,
/// the Follow pill), as a video player keeps it over its control bar. It comes back when full
/// screen ends, the page changes, the window goes inactive (another app, a dialog) or a menu opens
/// from the keyboard.</para>
/// <para>Cross-platform Avalonia only: the pointer takes <see cref="StandardCursorType.None"/>
/// through the Cursor property. The cursor shown is the one of the element under the pointer, and
/// a link or a lyric line sets its own (a hand), so the hidden cursor is set on the window and on
/// every element the pointer is over, at animation priority (above their own value), and taken off
/// again on the next movement, which leaves each element's own cursor exactly as it was.</para>
/// </summary>
public sealed class FullScreenPointerIdle : IDisposable
{
    /// <summary>The cursor set while the pointer is hidden.</summary>
    public static readonly Cursor HiddenCursor = new(StandardCursorType.None);

    /// <summary>Marks controls inside the page that the pointer stays visible over (chrome).</summary>
    public static readonly AttachedProperty<bool> KeepsPointerProperty =
        AvaloniaProperty.RegisterAttached<FullScreenPointerIdle, Control, bool>("KeepsPointer");

    public static bool GetKeepsPointer(Control control) => control.GetValue(KeepsPointerProperty);
    public static void SetKeepsPointer(Control control, bool value) => control.SetValue(KeepsPointerProperty, value);

    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private readonly Window _window;
    private readonly Func<bool> _applies;
    private readonly Func<Visual, bool> _isPage;
    private readonly IdlePointer _idle;
    private readonly DispatcherTimer _timer;
    private readonly List<IDisposable> _hidden = new();
    private readonly List<IDisposable> _subscriptions = new();
    private readonly HashSet<Popup> _openPopups = new();
    private readonly HashSet<Control> _openToolTips = new();
    private Point? _lastPoint;
    private bool _buttonHeld;
    private bool _disposed;

    /// <param name="window">The window whose pointer hides while it is full screen and active.</param>
    /// <param name="applies">The page and the setting allow it (read on every <see cref="Sync"/>).</param>
    /// <param name="isPage">The page itself: resting over anything that is not inside it keeps
    /// the pointer.</param>
    /// <param name="clock">Milliseconds now (tests move time on by hand).</param>
    /// <param name="isActive">Stands in for the window's activity (headless windows report active).</param>
    public FullScreenPointerIdle(Window window, Func<bool> applies, Func<Visual, bool> isPage,
        Func<long>? clock = null, Func<bool>? isActive = null, TimeSpan? idle = null)
    {
        _window = window;
        _applies = applies;
        _isPage = isPage;
        _nowMs = clock ?? ClockForTests ?? (() => Clock.ElapsedMilliseconds);
        _isActive = isActive ?? (() => window.IsActive);
        _idle = new IdlePointer(idle);
        _timer = new DispatcherTimer();
        _timer.Tick += OnTimerTick;

        window.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(InputElement.PointerPressedEvent, OnPointerButton, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(InputElement.PointerReleasedEvent, OnPointerButton, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(InputElement.PointerWheelChangedEvent, OnPointerButton, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(InputElement.GotFocusEvent, OnGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
        window.Activated += OnWindowActivity;
        window.Deactivated += OnWindowActivity;
        window.PropertyChanged += OnWindowPropertyChanged;
        window.Closed += OnWindowClosed;
        _subscriptions.Add(Popup.IsOpenProperty.Changed.AddClassHandler<Popup>(OnPopupIsOpenChanged));
        _subscriptions.Add(ToolTip.IsOpenProperty.Changed.AddClassHandler<Control>(OnToolTipIsOpenChanged));
        _subscriptions.Add(InputElement.IsPointerOverProperty.Changed.AddClassHandler<InputElement>(OnPointerOverChanged));
        Sync();
    }

    private readonly Func<long> _nowMs;

    /// <summary>Tests: the clock a window built from now on uses (the main window builds its own).</summary>
    internal static Func<long>? ClockForTests { get; set; }
    private readonly Func<bool> _isActive;

    private long NowMs() => _nowMs();

    /// <summary>The pointer is hidden now.</summary>
    public bool IsPointerHidden => _idle.IsHidden;

    /// <summary>True while the idle timer is pending (tests: nothing runs while hidden or off).</summary>
    internal bool IsTimerRunning => _timer.IsEnabled;

    /// <summary>Tests: the idle timer fires now.</summary>
    internal void FireTimerForTests() => OnTimerTick(null, EventArgs.Empty);

    /// <summary>Full screen, the page, the setting or the window's activity changed: re-decides
    /// whether the pointer may hide (it shows at once when not).</summary>
    public void Sync()
    {
        if (_disposed) return;
        var allowed = _window.WindowState == WindowState.FullScreen
                      && _isActive()
                      && _applies();
        var due = _idle.SetEnabled(allowed, NowMs());
        if (!allowed) _timer.Stop();
        else if (due is { } d) StartTimer(d);
        Apply();
    }

    private void OnWindowActivity(object? sender, EventArgs e) => Sync();

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == Visual.IsVisibleProperty) Sync();
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var at = e.GetPosition(_window);
        // Windows repeats a move at the same place (a window appearing under a still pointer, a
        // cursor change); only a real move shows the pointer.
        if (_lastPoint == at) return;
        _lastPoint = at;
        NoteButtons(e);
        Wake();
    }

    private void OnPointerButton(object? sender, PointerEventArgs e)
    {
        _lastPoint = e.GetPosition(_window);
        NoteButtons(e);
        Wake();
    }

    /// <summary>A button is down or something holds the pointer (a drag). On a release the
    /// capture still stands while the event tunnels (the control lets go after it): only the
    /// buttons count there.</summary>
    private void NoteButtons(PointerEventArgs e)
    {
        var p = e.GetCurrentPoint(_window).Properties;
        _buttonHeld = p.IsLeftButtonPressed || p.IsRightButtonPressed || p.IsMiddleButtonPressed
                      || p.IsXButton1Pressed || p.IsXButton2Pressed
                      || (e.RoutedEvent != InputElement.PointerReleasedEvent && e.Pointer.Captured != null);
    }

    private void OnGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (e.Source is TextBox) Wake();
    }

    private void OnPopupIsOpenChanged(Popup popup, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            // A popup of another window (the mini player) is that window's business; one with no
            // window yet (a menu being built) counts.
            var owner = TopLevel.GetTopLevel(popup.PlacementTarget ?? popup);
            if (owner != null && !ReferenceEquals(owner, _window)) return;
            _openPopups.Add(popup);
            // A menu opened from the keyboard: the pointer comes back to work it.
            Wake();
        }
        else
        {
            _openPopups.Remove(popup);
        }
    }

    private void OnToolTipIsOpenChanged(Control control, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            if (!ReferenceEquals(TopLevel.GetTopLevel(control), _window)) return;
            _openToolTips.Add(control);
            Wake();
        }
        else
        {
            _openToolTips.Remove(control);
        }
    }

    /// <summary>Something under a still, hidden pointer changed (the lyrics scrolled a new line
    /// under it): that element hides it too, or its own cursor (a hand) would show.</summary>
    private void OnPointerOverChanged(InputElement element, AvaloniaPropertyChangedEventArgs e)
    {
        if (!_idle.IsHidden || e.NewValue is not true) return;
        if (!ReferenceEquals(TopLevel.GetTopLevel(element), _window)) return;
        HideOn(element);
    }

    private void Wake()
    {
        if (_disposed) return;
        var wasHidden = _idle.IsHidden;
        if (_idle.Activity(NowMs(), _timer.IsEnabled) is { } due) StartTimer(due);
        if (wasHidden) Apply();
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (_disposed) return;
        if (_idle.Tick(NowMs(), IsHeld()) is { } next) StartTimer(next);
        else Apply();
    }

    private void StartTimer(TimeSpan due)
    {
        _timer.Interval = due;
        _timer.Start();
    }

    /// <summary>Something keeps the pointer on screen even though it rests.</summary>
    internal bool IsHeld() => HeldBy() != null;

    /// <summary>What keeps the pointer (tests and diagnostics), or null.</summary>
    internal string? HeldBy()
    {
        if (_openPopups.Count > 0) return "popup " + _openPopups.First();
        if (_openToolTips.Count > 0) return "tooltip on " + _openToolTips.First();
        if (_buttonHeld) return "button held";
        if (_window.FocusManager?.GetFocusedElement() is TextBox box) return "text box " + box.Name;
        return OverControls();
    }

    /// <summary>The pointer rests outside the page, or on a part of it marked as controls.</summary>
    private string? OverControls()
    {
        if (_lastPoint is not { } at || _window.InputHitTest(at) is not Visual hit) return null;
        for (Visual? v = hit; v != null; v = v.GetVisualParent())
        {
            if (v is Control c && GetKeepsPointer(c)) return "controls " + (c.Name ?? c.GetType().Name);
            if (_isPage(v)) return null;
        }
        return "outside the page, on " + ((hit as Control)?.Name ?? hit.GetType().Name);
    }

    private void Apply()
    {
        if (_idle.IsHidden)
        {
            if (_hidden.Count > 0) return;
            HideOn(_window);
            if (_lastPoint is { } at && _window.InputHitTest(at) is Visual hit)
                for (Visual? v = hit; v != null && !ReferenceEquals(v, _window); v = v.GetVisualParent())
                    if (v is InputElement element) HideOn(element);
        }
        else
        {
            foreach (var token in _hidden) token.Dispose();
            _hidden.Clear();
        }
    }

    private void HideOn(InputElement element)
    {
        if (element.SetValue(InputElement.CursorProperty, HiddenCursor, BindingPriority.Animation) is { } token)
            _hidden.Add(token);
    }

    private void OnWindowClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        foreach (var s in _subscriptions) s.Dispose();
        _subscriptions.Clear();
        foreach (var token in _hidden) token.Dispose();
        _hidden.Clear();
        _window.RemoveHandler(InputElement.PointerMovedEvent, OnPointerMoved);
        _window.RemoveHandler(InputElement.PointerPressedEvent, OnPointerButton);
        _window.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerButton);
        _window.RemoveHandler(InputElement.PointerWheelChangedEvent, OnPointerButton);
        _window.RemoveHandler(InputElement.GotFocusEvent, OnGotFocus);
        _window.Activated -= OnWindowActivity;
        _window.Deactivated -= OnWindowActivity;
        _window.PropertyChanged -= OnWindowPropertyChanged;
        _window.Closed -= OnWindowClosed;
    }
}
