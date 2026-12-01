using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// The Audio / Video switch and its "Wrong video?" button get out of the way (Discord 11-29,
/// Halil: "it should auto-hide when Noctis isn't hovered or active so the lyrics stay clean,
/// especially in fullscreen"). The page had no chrome that hid on its own (the island hides only
/// by a setting, the Follow pill by scroll state, the timeline thumb by hover style), so this is
/// the one mechanism: <see cref="IdleChrome"/> state, one one-shot timer that runs only while
/// the switch shows, pointer events. Shown on pointer movement over the page and when the switch
/// appears or takes keyboard focus; faded out 3 s after the pointer rests, at once when it leaves
/// the page or the window goes inactive; kept while hovered or focused from the keyboard. Faded,
/// not removed: Tab still reaches it and focusing it brings it back. A mouse click leaves the
/// clicked segment focused too, and that focus held the switch on screen for good (12-01 b): only
/// focus that came from Tab or the arrow keys holds it.
/// </summary>
public partial class LyricsView
{
    internal static readonly TimeSpan ChromeFade = TimeSpan.FromMilliseconds(220);

    private readonly IdleChrome _chrome = new();
    private DispatcherTimer? _chromeTimer;
    private static readonly Stopwatch ChromeClock = Stopwatch.StartNew();

    /// <summary>Tests move time on.</summary>
    internal Func<long> ChromeNowMs { get; set; } = () => ChromeClock.ElapsedMilliseconds;

    /// <summary>The switch shows (tests).</summary>
    internal bool IsMusicVideoChromeShown => _chrome.IsShown;

    private bool ChromeApplies => _pageAttached && DataContext is LyricsViewModel { Player.HasMusicVideo: true };

    private void HookMusicVideoChrome()
    {
        AddHandler(PointerMovedEvent, OnChromePointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerExited += OnChromePointerExited;
        MusicVideoChrome.AddHandler(GotFocusEvent, OnChromeGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>The last focus inside the switch came from the keyboard (Tab, arrows).</summary>
    private bool _chromeFocusFromKeyboard;

    private void OnChromeGotFocus(object? sender, FocusChangedEventArgs e)
    {
        _chromeFocusFromKeyboard = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional;
        WakeChrome();
    }

    /// <summary>Someone is on the switch from the keyboard: it stays.</summary>
    private bool ChromeHasKeyboardFocus => _chromeFocusFromKeyboard && MusicVideoChrome.IsKeyboardFocusWithin;

    private void OnChromePointerMoved(object? sender, PointerEventArgs e)
    {
        if (ChromeApplies) WakeChrome();
    }

    /// <summary>NOCTIS_DRIVE only ("chromeleave ignore"): a window driven by posted mouse messages
    /// gets the system's pointer-left at once (the real cursor is elsewhere), which would hide the
    /// switch right after the move that showed it.</summary>
    internal static bool IgnorePointerLeaveForDrive { get; set; }

    private void OnChromePointerExited(object? sender, PointerEventArgs e)
    {
        if (!ChromeApplies || (IgnorePointerLeaveForDrive && sender != null)) return;
        _chrome.PointerLeft(ChromeHasKeyboardFocus);
        ApplyChrome();
    }

    private void OnChromeWindowDeactivated(object? sender, EventArgs e)
    {
        if (!ChromeApplies) return;
        _chrome.Deactivated();
        ApplyChrome();
    }

    /// <summary>Tests stand in for the window's activity (headless windows stay active).</summary>
    internal Func<bool>? ChromeWindowIsActive { get; set; }

    private bool HostWindowIsActive() => _hostWindow?.IsActive != false;

    /// <summary>The switch appeared (a song with a music video) or went: show it for a while, or
    /// stop the timer. In an inactive window it appears hidden (12-01 b: each song with a video
    /// brought it back for 3 s over the lyrics while another app was in front); the first pointer
    /// movement over the page shows it.</summary>
    private void SyncMusicVideoChrome()
    {
        if (!ChromeApplies) StopChromeTimer();
        else if (ChromeWindowIsActive?.Invoke() ?? HostWindowIsActive()) WakeChrome();
        else if (_chrome.IsShown)
        {
            _chrome.Deactivated();
            ApplyChrome();
        }
    }

    private void WakeChrome()
    {
        var wasShown = _chrome.IsShown;
        if (_chrome.Wake(ChromeNowMs(), _chromeTimer?.IsEnabled == true) is { } due) StartChromeTimer(due);
        if (!wasShown) ApplyChrome();
    }

    private void OnChromeTimerTick(object? sender, EventArgs e)
    {
        StopChromeTimer();
        if (!ChromeApplies) return;
        var held = MusicVideoChrome.IsPointerOver || ChromeHasKeyboardFocus;
        if (_chrome.Tick(ChromeNowMs(), held) is { } next) StartChromeTimer(next);
        else ApplyChrome();
    }

    /// <summary>Tests: the timer fires now.</summary>
    internal void FireChromeTimerForTests() => OnChromeTimerTick(null, EventArgs.Empty);

    /// <summary>Tests: the window went inactive.</summary>
    internal void DeactivateWindowForTests() => OnChromeWindowDeactivated(null, EventArgs.Empty);

    /// <summary>Tests: the pointer left the page.</summary>
    internal void PointerLeftForTests() => OnChromePointerExited(null, null!);

    private void StartChromeTimer(TimeSpan due)
    {
        _chromeTimer ??= CreateChromeTimer();
        _chromeTimer.Interval = due;
        _chromeTimer.Start();
    }

    private DispatcherTimer CreateChromeTimer()
    {
        var timer = new DispatcherTimer();
        timer.Tick += OnChromeTimerTick;
        return timer;
    }

    private void StopChromeTimer() => _chromeTimer?.Stop();

    /// <summary>True while the timer is pending (tests: nothing runs while hidden).</summary>
    internal bool IsChromeTimerRunning => _chromeTimer?.IsEnabled == true;

    private void ApplyChrome()
    {
        var shown = _chrome.IsShown;
        // Hidden takes no pointer: a tap, or the first click on an inactive window (no move before
        // it), must not switch Audio / Video on a control nobody can see. Tab still focuses it,
        // and focusing it shows it (GotFocus wakes the chrome).
        MusicVideoChrome.IsHitTestVisible = shown;
        FadeTo(MusicVideoChrome, shown ? 1 : 0, _pageAttached && VisualRoot != null ? ChromeFade : TimeSpan.Zero);
        if (!shown) StopChromeTimer();
    }

    /// <summary>The page left the screen: no timer while away; it opens shown on the next visit.</summary>
    private void ResetMusicVideoChrome()
    {
        StopChromeTimer();
        _chrome.Wake(ChromeNowMs(), timerRunning: true);
        MusicVideoChrome.Transitions = null;
        MusicVideoChrome.Opacity = 1;
        MusicVideoChrome.IsHitTestVisible = true;
    }
}
