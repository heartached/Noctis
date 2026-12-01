using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Noctis.Controls;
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

    private bool ChromeApplies => _pageAttached && MusicVideoChromeOnPage;

    // ── The switch follows the picture, not the address (Discord 11-29, Halil: "it seems to find
    // one, then fails to load it properly and causes the lyrics page to kind of reload"). The
    // switch, its round buttons, the lyrics' clear band under it and the narrow header's room
    // came with the stream's address: a stream that never played (a 403, a hung upstream: 36 s
    // with the switch up and no picture, measured 12-01 b) put them up and took them down again,
    // once more per retry. Now they come with the first picture of the song's music video and stay
    // for that song: through the Audio / Video hand-over (the next layer has no frame for a few
    // ms), a seek, a pause, a stall, the page leaving and coming back, and a new address for the
    // same song (expiry refresh, another quality). The video going (a failed load) or another song
    // takes them away until that video shows a picture.

    /// <summary>The song whose music video has shown a picture on this page (NoTrack without a
    /// song), else null.</summary>
    private object? _musicVideoPicturedFor;
    private static readonly object NoTrack = new();

    /// <summary>The switch and what makes room for it are on the page (tests read it too).</summary>
    internal bool MusicVideoChromeOnPage =>
        _musicVideoPicturedFor != null
        && DataContext is LyricsViewModel { Player: { HasMusicVideo: true } player }
        && ReferenceEquals(player.CurrentTrack ?? NoTrack, _musicVideoPicturedFor);

    /// <summary>The music video's address or the song changed, a layer's picture came or went, or
    /// the page came back: re-decides whether the switch is on the page.</summary>
    private void SyncMusicVideoPictured()
    {
        if (DataContext is not LyricsViewModel { Player: var player }) return;
        if (!player.HasMusicVideo || !ReferenceEquals(player.CurrentTrack ?? NoTrack, _musicVideoPicturedFor))
            _musicVideoPicturedFor = null;
        if (_musicVideoPicturedFor == null && player.HasMusicVideo
            && (Pictured(MusicVideoBackdrop) || Pictured(MusicVideo) || Pictured(MusicVideoFullSize)))
            _musicVideoPicturedFor = player.CurrentTrack ?? NoTrack;
        var onPage = MusicVideoChromeOnPage;
        if (MusicVideoChrome.IsVisible == onPage) return;
        MusicVideoChrome.IsVisible = onPage;
        ApplyNarrowHeaderPadding();
        UpdateLyricsEdgeMask();
        SyncMusicVideoChrome();

        bool Pictured(VideoBackdrop layer) =>
            layer.HasFrame && layer.IsActive && string.Equals(layer.Source, player.CurrentMusicVideoPath, StringComparison.Ordinal);
    }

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
