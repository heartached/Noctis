using Avalonia;
using Avalonia.VisualTree;

namespace Noctis.Helpers;

/// <summary>
/// Whether a visual is hidden behind a sheet's still backdrop: the Settings sheet's
/// <see cref="Noctis.Controls.BlurredBackdrop"/> shows a still copy of the app (its stand-in, or
/// with Liquid Glass on its opaque snapshot) and stops drawing the app itself. Nothing under it can
/// be seen until the copy is taken down, so frame-driven work there (the lyric sweep and glide, an
/// animated background, a visualizer) can wait (owner 11-30: Settings open over the lyrics page
/// while playing cost ~43 % of a core and retook the copy up to 30 times a second).
///
/// Derived, never latched by a caller: the backdrop marks the host it hides exactly while it hides
/// it (<see cref="Noctis.Controls.BlurredBackdrop"/>.ApplyHostHidden, the one place the host's Opacity goes to 0
/// and back), and <see cref="IsCovered"/> reads the visual's ancestors at the time it is asked. A
/// visual that is detached, moved out from under the host, or under a host shown again is not
/// covered, whatever happened in between. <see cref="Changed"/> tells listeners to look again.
/// </summary>
public static class SheetCover
{
    /// <summary>Set by the backdrop on the host it hides, while it hides it. Not inherited: the
    /// state lives on the host alone, so clearing it there clears it everywhere.</summary>
    public static readonly AttachedProperty<bool> HidesProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("Hides", typeof(SheetCover));

    /// <summary>Raised on the UI thread after a host became hidden or shown again.</summary>
    public static event EventHandler? Changed;

    /// <summary>True while <paramref name="visual"/> is attached under a host a backdrop hides.</summary>
    public static bool IsCovered(Visual? visual)
    {
        for (var v = visual; v is not null; v = v.GetVisualParent())
            if (v.GetValue(HidesProperty)) return true;
        return false;
    }

    internal static void Set(Visual host, bool hides)
    {
        if (host.GetValue(HidesProperty) == hides) return;
        if (hides) host.SetValue(HidesProperty, true);
        else host.ClearValue(HidesProperty);
        Changed?.Invoke(host, EventArgs.Empty);
    }
}
