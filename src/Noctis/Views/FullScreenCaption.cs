using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace Noctis.Views;

/// <summary>
/// GitHub #289: in full screen the window has no title bar, so with the mouse there was no way to
/// leave full screen or close the app. The window's buttons (Exit full screen, Close) come down at
/// the top-right corner when the pointer touches the top edge, stay while it is on them and go
/// away a moment after it leaves; the same way the hidden sidebar peeks in from the left edge
/// (<see cref="SidebarEdgePeek"/>). They also show for a moment whenever full screen starts or the
/// full-screen window comes back, so they can be found.
/// </summary>
internal sealed class FullScreenCaption
{
    private readonly Border _edge;
    private readonly Border _bar;
    private readonly Func<bool> _isFullScreen;
    private int _epoch;

    public FullScreenCaption(Border edge, Border bar, Func<bool> isFullScreen)
    {
        _edge = edge;
        _bar = bar;
        _isFullScreen = isFullScreen;
        _edge.PropertyChanged += OnPointerOverChanged;
        _bar.PropertyChanged += OnPointerOverChanged;
    }

    /// <summary>How long the pointer may be off the edge and the buttons before they go.</summary>
    public TimeSpan CloseDelay { get; init; } = TimeSpan.FromMilliseconds(400);

    /// <summary>How long the buttons show when full screen starts.</summary>
    public TimeSpan IntroDuration { get; init; } = TimeSpan.FromSeconds(2.5);

    /// <summary>The fade out (MainWindow.axaml's transitions) before the buttons leave the tree.</summary>
    private static readonly TimeSpan FadeOut = TimeSpan.FromMilliseconds(180);

    public bool IsRevealed { get; private set; }

    /// <summary>The window state or visibility changed. <paramref name="announce"/>: full screen
    /// just started or the window came back in it, so show the buttons for a moment.</summary>
    public void Sync(bool announce)
    {
        var full = _isFullScreen();
        _edge.IsVisible = full;
        if (!full)
        {
            Reveal(false, animate: false);
            return;
        }
        if (!announce) return;
        Reveal(true);
        QueueHide(IntroDuration);
    }

    private void OnPointerOverChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != InputElement.IsPointerOverProperty || !_isFullScreen()) return;
        if (_edge.IsPointerOver || _bar.IsPointerOver)
        {
            ++_epoch; // a pending hide must not take them away from under the pointer
            Reveal(true);
        }
        else if (IsRevealed)
        {
            QueueHide(CloseDelay);
        }
    }

    private void QueueHide(TimeSpan delay)
    {
        var epoch = ++_epoch;
        DispatcherTimer.RunOnce(() =>
        {
            if (epoch != _epoch || _edge.IsPointerOver || _bar.IsPointerOver) return;
            Reveal(false);
        }, delay, DispatcherPriority.Background);
    }

    private void Reveal(bool on, bool animate = true)
    {
        var epoch = ++_epoch;
        IsRevealed = on;
        // Hidden, it takes no clicks: the page's own corner buttons are under it.
        _bar.IsHitTestVisible = on;
        if (on)
        {
            _bar.IsVisible = true;
            // A frame later, so the slide down plays from where it rests hidden.
            Dispatcher.UIThread.Post(() =>
            {
                if (IsRevealed) _bar.Classes.Add("revealed");
            }, DispatcherPriority.Render);
            return;
        }
        _bar.Classes.Remove("revealed");
        if (!animate)
        {
            _bar.IsVisible = false;
            return;
        }
        DispatcherTimer.RunOnce(() =>
        {
            if (epoch == _epoch && !IsRevealed) _bar.IsVisible = false;
        }, FadeOut);
    }
}
