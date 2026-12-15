namespace Noctis.Helpers;

/// <summary>
/// Whether the mouse pointer is hidden because it rested (Discord 12-08: "In fullscreen lyrics and
/// cover flow mode the cursor would disappear after a few sec of inactivity"). Pure state, like
/// <see cref="IdleChrome"/>: the view says when hiding is allowed (full screen, the page, the
/// setting, an active window), feeds it pointer activity and one-shot timer ticks, and reads
/// <see cref="IsHidden"/>. The timer only runs while the pointer shows and hiding is allowed.
/// </summary>
public sealed class IdlePointer
{
    /// <summary>How long the pointer may rest before it hides.</summary>
    public static readonly TimeSpan DefaultIdle = TimeSpan.FromSeconds(3);

    private readonly long _idleMs;
    private long _lastActivityMs;

    public IdlePointer(TimeSpan? idle = null) => _idleMs = (long)(idle ?? DefaultIdle).TotalMilliseconds;

    /// <summary>The pointer may hide here and now.</summary>
    public bool IsEnabled { get; private set; }

    /// <summary>The pointer is hidden.</summary>
    public bool IsHidden { get; private set; }

    /// <summary>
    /// Hiding became allowed or not. Allowed: the idle time starts now and the timer's delay is
    /// returned. Not allowed (left full screen or the page, the window went inactive, the setting
    /// went off): the pointer shows at once and no timer runs (null).
    /// </summary>
    public TimeSpan? SetEnabled(bool enabled, long nowMs)
    {
        if (enabled == IsEnabled) return null;
        IsEnabled = enabled;
        IsHidden = false;
        if (!enabled) return null;
        _lastActivityMs = nowMs;
        return TimeSpan.FromMilliseconds(_idleMs);
    }

    /// <summary>
    /// The pointer moved, a button or the wheel was used, or something asked for it (a menu
    /// opened): it shows, and hides after the idle time unless something else happens. Returns
    /// the delay for the timer when one must be started (none pending), else null: a pending
    /// timer picks the new time up when it fires, so a moving pointer restarts no timer.
    /// </summary>
    public TimeSpan? Activity(long nowMs, bool timerRunning)
    {
        _lastActivityMs = nowMs;
        IsHidden = false;
        if (!IsEnabled || timerRunning) return null;
        return TimeSpan.FromMilliseconds(_idleMs);
    }

    /// <summary>The timer fired. <paramref name="held"/>: something keeps the pointer (a menu is
    /// open, a button is held, a text box has focus, it rests on the controls), so it stays and
    /// the idle time starts again from now. Returns when to fire next, or null once hidden (or
    /// when hiding is not allowed).</summary>
    public TimeSpan? Tick(long nowMs, bool held)
    {
        if (!IsEnabled || IsHidden) return null;
        if (held) _lastActivityMs = nowMs;
        var left = _lastActivityMs + _idleMs - nowMs;
        if (left > 0) return TimeSpan.FromMilliseconds(left);
        IsHidden = true;
        return null;
    }
}
