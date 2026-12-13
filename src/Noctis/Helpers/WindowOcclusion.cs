using System.Runtime.InteropServices;

namespace Noctis.Helpers;

/// <summary>
/// Whether a window is fully covered by other windows (Windows only). A Noctis window behind a
/// maximized browser kept decoding its music video unless "Pause while in the background" was on;
/// minimized, hidden and under-Settings were already held (<see cref="Controls.VideoBackdrop"/>).
/// <para>
/// Conservative by design: only windows above ours in the Z-order that are visible, not
/// minimized, not cloaked (another virtual desktop, a suspended app) and plainly opaque (not
/// layered, not click-through, not drawn by DirectComposition without a redirection surface) count,
/// each by its visible frame (DWM's extended frame bounds, not the invisible resize border). Our
/// window counts as covered only when those rectangles leave none of it. Any doubt (an API
/// failure, too many pieces left) says visible. Our own window cloaked (on another virtual
/// desktop) counts as covered.
/// </para>
/// </summary>
internal static class WindowOcclusion
{
    /// <summary>A screen rectangle, right and bottom exclusive.</summary>
    internal readonly record struct Box(int Left, int Top, int Right, int Bottom)
    {
        public bool IsEmpty => Right <= Left || Bottom <= Top;
    }

    /// <summary>A window above ours, as the walk saw it.</summary>
    internal readonly record struct Above(Box Bounds, bool Visible, bool Minimized, bool Cloaked, bool Opaque)
    {
        public bool Covers => Visible && !Minimized && !Cloaked && Opaque && !Bounds.IsEmpty;
    }

    /// <summary>Past this many uncovered pieces the answer is "visible" (a cut-up layout is not worth the work).</summary>
    internal const int MaxPieces = 256;

    /// <summary>
    /// Whether <paramref name="above"/> (the windows over the target, any order) leave nothing of
    /// <paramref name="target"/> uncovered. An empty target is never covered. Pure; internal for tests.
    /// </summary>
    internal static bool IsFullyCovered(Box target, IEnumerable<Above> above)
    {
        if (target.IsEmpty) return false;
        var open = new List<Box> { target };
        foreach (var w in above)
        {
            if (!w.Covers) continue;
            open = Subtract(open, w.Bounds);
            if (open.Count == 0) return true;
            if (open.Count > MaxPieces) return false;
        }
        return false;
    }

    /// <summary>The parts of <paramref name="pieces"/> outside <paramref name="cut"/> (each piece split
    /// into at most four). Pure; internal for tests.</summary>
    internal static List<Box> Subtract(List<Box> pieces, Box cut)
    {
        var result = new List<Box>(pieces.Count + 4);
        foreach (var p in pieces)
        {
            var l = Math.Max(p.Left, cut.Left);
            var t = Math.Max(p.Top, cut.Top);
            var r = Math.Min(p.Right, cut.Right);
            var b = Math.Min(p.Bottom, cut.Bottom);
            if (r <= l || b <= t)
            {
                result.Add(p); // no overlap
                continue;
            }
            if (p.Top < t) result.Add(new Box(p.Left, p.Top, p.Right, t));          // band above the cut
            if (b < p.Bottom) result.Add(new Box(p.Left, b, p.Right, p.Bottom));    // band below
            if (p.Left < l) result.Add(new Box(p.Left, t, l, b));                   // left of it, beside the cut
            if (r < p.Right) result.Add(new Box(r, t, p.Right, b));                 // right of it
        }
        return result;
    }

    /// <summary>Most windows walked above ours before giving up (answer: visible).</summary>
    private const int MaxWindows = 2048;

    /// <summary>
    /// Whether the top-level window <paramref name="hwnd"/> is fully covered or cloaked now. Null
    /// when it cannot tell (not Windows, no handle, an API failure): callers treat that as visible.
    /// </summary>
    public static bool? IsCovered(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return null;
        try
        {
            if (!IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return null;
            if (IsCloaked(hwnd)) return true;
            if (FrameBounds(hwnd) is not { } target) return null;
            var above = new List<Above>();
            var h = GetWindow(hwnd, GW_HWNDPREV);
            for (var i = 0; h != IntPtr.Zero; i++)
            {
                if (i >= MaxWindows) return null;
                if (IsWindowVisible(h))
                {
                    var minimized = IsIconic(h);
                    var bounds = minimized ? null : FrameBounds(h);
                    if (bounds is { } box)
                        above.Add(new Above(box, true, minimized, IsCloaked(h), IsOpaque(h)));
                }
                h = GetWindow(h, GW_HWNDPREV);
            }
            return IsFullyCovered(target, above);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsCloaked(IntPtr hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static Box? FrameBounds(IntPtr hwnd)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, Marshal.SizeOf<RECT>()) != 0
            && !GetWindowRect(hwnd, out r))
            return null;
        var box = new Box(r.Left, r.Top, r.Right, r.Bottom);
        return box.IsEmpty ? null : box;
    }

    /// <summary>Plainly opaque: not layered (per-pixel or whole-window alpha, colour keys), not
    /// click-through, and not a DirectComposition window without a redirection surface (those may
    /// draw see-through content).</summary>
    private static bool IsOpaque(IntPtr hwnd)
    {
        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        return (ex & (WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOREDIRECTIONBITMAP)) == 0;
    }

    private const uint GW_HWNDPREV = 3;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x00000020;
    private const long WS_EX_LAYERED = 0x00080000;
    private const long WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
}
