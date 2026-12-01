namespace Noctis.Helpers;

/// <summary>
/// Show / hide state of chrome that gets out of the way when the pointer rests (Discord 11-29,
/// Halil: the lyrics page's Audio / Video pill "should auto-hide when Noctis isn't hovered or
/// active so the lyrics stay clean, especially in fullscreen"). Pure state: the view feeds it
/// pointer movement, leaving, the window going inactive, and one-shot timer ticks; it says
/// whether the chrome shows and when the next tick is due. Nothing runs while it is hidden.
/// </summary>
public sealed class IdleChrome
{
    /// <summary>How long the pointer may rest before the chrome fades out.</summary>
    public static readonly TimeSpan DefaultIdle = TimeSpan.FromSeconds(3);

    private readonly long _idleMs;
    private long _lastActivityMs;

    public IdleChrome(TimeSpan? idle = null) => _idleMs = (long)(idle ?? DefaultIdle).TotalMilliseconds;

    /// <summary>The chrome is shown.</summary>
    public bool IsShown { get; private set; } = true;

    /// <summary>
    /// The pointer moved over the page, the chrome took keyboard focus, or it just appeared:
    /// it shows, and hides after the idle time unless something else happens. Returns the delay
    /// for the timer when one must be started (it was hidden or had none pending), else null:
    /// a running timer picks the new time up when it fires, so moving the pointer costs no
    /// timer restart.
    /// </summary>
    public TimeSpan? Wake(long nowMs, bool timerRunning)
    {
        _lastActivityMs = nowMs;
        IsShown = true;
        return timerRunning ? null : TimeSpan.FromMilliseconds(_idleMs);
    }

    /// <summary>The timer fired. <paramref name="held"/>: the pointer is on the chrome or it has
    /// keyboard focus, so it stays (and the idle time starts again from now). Returns when to
    /// fire next, or null once hidden (no timer runs while hidden).</summary>
    public TimeSpan? Tick(long nowMs, bool held)
    {
        if (!IsShown) return null;
        if (held) _lastActivityMs = nowMs;
        var left = _lastActivityMs + _idleMs - nowMs;
        if (left > 0) return TimeSpan.FromMilliseconds(left);
        IsShown = false;
        return null;
    }

    /// <summary>The pointer left the page or the window: hidden at once, unless the chrome has
    /// keyboard focus (someone is tabbing through it).</summary>
    public void PointerLeft(bool hasKeyboardFocus)
    {
        if (!hasKeyboardFocus) IsShown = false;
    }

    /// <summary>The window went inactive: hidden at once.</summary>
    public void Deactivated() => IsShown = false;
}
