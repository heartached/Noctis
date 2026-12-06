using System;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using Noctis.Models;

namespace Noctis.Helpers;

/// <summary>
/// Where the mini player sits among other windows (GitHub #272, a Linux user: "it comes as an
/// overlay on every app I open; I want it to stay on the desktop"). What each platform can do:
/// <list type="bullet">
/// <item>Always on top and Normal are Avalonia's own Topmost, on every platform.</item>
/// <item>Desktop on Windows: the window is kept at HWND_BOTTOM (<see cref="DesktopLayerKeeper"/>
/// forces every z-order change there, so a click or an activation does not raise it). Measured
/// 12-06 on Windows 11 with a probe window: HWND_BOTTOM lands just above Progman, so it stays
/// on the desktop, under every app window. It also has no minimize box, which is what makes
/// Show desktop / Minimize all pass a window over (see <see cref="MiniPlayerPin"/>).</item>
/// <item>Desktop on Linux: EWMH _NET_WM_STATE_BELOW (<see cref="X11BelowState"/>), which
/// Avalonia's X11 backend does not expose (it sets only _NET_WM_STATE_ABOVE for Topmost).
/// Avalonia 12 has no Wayland backend; under a Wayland session the app runs on XWayland and
/// the compositor's X11 window manager reads the same hint.</item>
/// <item>macOS: Avalonia offers no level below normal; reaching NSWindow's level through the
/// native handle is untested there, so Desktop is not offered.</item>
/// </list>
/// </summary>
public static class MiniPlayerLayers
{
    /// <summary>Whether <paramref name="layer"/> does what it says on this platform.</summary>
    public static bool IsSupported(MiniPlayerLayer layer) => IsSupported(layer,
        OperatingSystem.IsWindows(), OperatingSystem.IsLinux());

    internal static bool IsSupported(MiniPlayerLayer layer, bool windows, bool linux) => layer switch
    {
        MiniPlayerLayer.OnTop or MiniPlayerLayer.Normal => true,
        MiniPlayerLayer.Desktop => windows || linux,
        _ => false,
    };

    /// <summary>The stored choice where the platform honours it, else always on top (a
    /// settings file synced from another computer must not leave a dead state).</summary>
    public static MiniPlayerLayer Effective(MiniPlayerLayer stored) =>
        IsSupported(stored) ? stored : MiniPlayerLayer.OnTop;

    public static bool IsTopmost(MiniPlayerLayer layer) => layer == MiniPlayerLayer.OnTop;

    /// <summary>The window's minimize box: a desktop widget has none (Show desktop then passes
    /// it over, as it does a pinned mini player); on top it follows the pin; Normal keeps it.</summary>
    public static bool CanMinimize(MiniPlayerLayer layer, bool pinned) => layer switch
    {
        MiniPlayerLayer.Desktop => false,
        MiniPlayerLayer.OnTop => MiniPlayerPin.CanMinimize(pinned),
        _ => true,
    };
}

/// <summary>
/// Windows: keeps a window at the bottom of the z-order. Every position change that touches
/// the z-order (an activation by click, the taskbar, Alt+Tab, Show) goes through
/// WM_WINDOWPOSCHANGING, where its insert-after is turned into HWND_BOTTOM; moves and resizes
/// (SWP_NOZORDER) pass untouched. The window still takes clicks, keys and drags.
/// </summary>
public sealed class DesktopLayerKeeper : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly SubclassProc _proc;
    private bool _installed;

    public DesktopLayerKeeper(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _proc = WndProc; // kept alive for as long as the subclass is installed
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return;
        _installed = SetWindowSubclass(hwnd, _proc, (UIntPtr)SubclassId, IntPtr.Zero);
        SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
    }

    /// <summary>True when a WM_WINDOWPOSCHANGING with these flags reorders the window (and so
    /// must be sent to the bottom instead).</summary>
    public static bool ChangesZOrder(uint flags) => (flags & SwpNoZOrder) == 0;

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr refData)
    {
        if (msg == WmWindowPosChanging && lParam != IntPtr.Zero)
        {
            // WINDOWPOS: hwnd, hwndInsertAfter, x, y, cx, cy, flags.
            var flags = (uint)Marshal.ReadInt32(lParam, 2 * IntPtr.Size + 16);
            if (ChangesZOrder(flags))
                Marshal.WriteIntPtr(lParam, IntPtr.Size, HwndBottom);
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (!_installed) return;
        _installed = false;
        RemoveWindowSubclass(_hwnd, _proc, (UIntPtr)SubclassId);
    }

    private const uint WmWindowPosChanging = 0x0046;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndBottom = new(1);
    private const uint SubclassId = 0x4E4D; // "NM"

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr refData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc proc, UIntPtr id, IntPtr refData);
    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc proc, UIntPtr id);
    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}

/// <summary>
/// Linux (X11, XWayland): adds or removes EWMH _NET_WM_STATE_BELOW on a window, the way
/// Avalonia's own X11Window.ChangeWMAtoms sets _NET_WM_STATE_ABOVE for Topmost: before the
/// window is mapped by writing the property (the window manager reads it when it manages the
/// window), and always by a _NET_WM_STATE client message to the root window. Uses its own
/// display connection (window ids are server-wide), the libX11 the X11 backend already loads.
/// </summary>
public static class X11BelowState
{
    public static void Apply(IntPtr window, bool below, bool mapped)
    {
        if (!OperatingSystem.IsLinux() || window == IntPtr.Zero) return;
        try
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return;
            try
            {
                var state = XInternAtom(display, "_NET_WM_STATE", false);
                var belowAtom = XInternAtom(display, "_NET_WM_STATE_BELOW", false);
                // Before the map only ever added (the window opens Below); every later change
                // is a message, which the window manager answers for a managed window.
                if (!mapped && below)
                    XChangeProperty(display, window, state, XaAtom, 32, PropModeAppend, new[] { belowAtom }, 1);
                var ev = new XClientMessageEvent
                {
                    type = ClientMessage,
                    send_event = 1,
                    window = window,
                    message_type = state,
                    format = 32,
                    l0 = (IntPtr)(below ? 1 : 0),
                    l1 = belowAtom,
                    l2 = IntPtr.Zero,
                    l3 = (IntPtr)1, // source: an application
                };
                XSendEvent(display, XDefaultRootWindow(display), false,
                    (IntPtr)(SubstructureRedirectMask | SubstructureNotifyMask), ref ev);
                XFlush(display);
            }
            finally
            {
                XCloseDisplay(display);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // No libX11: nothing to tell.
        }
    }

    private const int ClientMessage = 33;
    private const long SubstructureNotifyMask = 1L << 19, SubstructureRedirectMask = 1L << 20;
    private static readonly IntPtr XaAtom = (IntPtr)4;
    private const int PropModeAppend = 2;

    /// <summary>XClientMessageEvent inside the 24-long XEvent union (LP64 layout).</summary>
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    private struct XClientMessageEvent
    {
        public int type;
        public IntPtr serial;
        public int send_event;
        public IntPtr display;
        public IntPtr window;
        public IntPtr message_type;
        public int format;
        public IntPtr l0, l1, l2, l3, l4;
    }

    [DllImport("libX11.so.6")]
    private static extern IntPtr XOpenDisplay(IntPtr display);
    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);
    [DllImport("libX11.so.6")]
    private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")]
    private static extern int XSendEvent(IntPtr display, IntPtr window, bool propagate, IntPtr mask, ref XClientMessageEvent ev);
    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type,
        int format, int mode, IntPtr[] data, int count);
    [DllImport("libX11.so.6")]
    private static extern int XFlush(IntPtr display);
}

/// <summary>
/// The mini player's pin (Discord request: keep it on screen through Show desktop, Minimize
/// all and games). Windows only. Measured on Windows 11 (26200) with probe windows styled
/// like the mini player:
/// <list type="bullet">
/// <item>Show desktop (Win+D, the taskbar corner) and Minimize all (Win+M) MINIMIZE every
/// taskbar window that has a minimize box — Topmost alone does not exempt it. The shell does
/// this with a direct state change, not WM_SYSCOMMAND, so swallowing SC_MINIMIZE does nothing.
/// A window without WS_MINIMIZEBOX is skipped, keeps its taskbar button and never moves.
/// Un-minimizing after the fact works too, but it flickers and, worse, the undo of Show desktop
/// then left another app's window stuck always-on-top.</item>
/// <item>A borderless fullscreen game that re-asserts HWND_TOPMOST in its own focus handler
/// (GLFW does) lands above a plain Topmost window; re-asserting once on the foreground change
/// loses that race, re-asserting again a little later wins it.</item>
/// </list>
/// So pinned = no minimize box (<see cref="CanMinimize"/>) + <see cref="TopmostKeeper"/>.
/// </summary>
public static class MiniPlayerPin
{
    /// <summary>Only Windows has the behaviour this fixes and the means to fix it; elsewhere
    /// the mini player is already always-on-top and the button is hidden.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>The window's minimize box: dropped while pinned, which is exactly what makes
    /// the shell's Show desktop / Minimize all pass it over. Unpinned keeps today's default.</summary>
    public static bool CanMinimize(bool pinned) => !pinned;

    /// <summary>When the mini player puts itself back on top after a foreground change: at
    /// once, then again after the new foreground window's own focus handling has had time to
    /// raise it (a fullscreen game re-asserting HWND_TOPMOST).</summary>
    public static readonly TimeSpan[] ReassertDelays =
    {
        TimeSpan.Zero, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(1000),
    };

    /// <summary>A foreground change is worth answering only while pinned and shown, and only
    /// when some OTHER window took the foreground.</summary>
    public static bool ShouldReassert(IntPtr foreground, IntPtr self, bool pinned, bool shown) =>
        pinned && shown && self != IntPtr.Zero && foreground != IntPtr.Zero && foreground != self;
}

/// <summary>
/// Puts a window back at the top of the topmost band whenever another window takes the
/// foreground (EVENT_SYSTEM_FOREGROUND, out of context, so the callback arrives on the UI
/// thread's message loop). Never activates or shows the window.
/// </summary>
public sealed class TopmostKeeper : IDisposable
{
    private readonly Func<IntPtr> _hwnd;
    private readonly Func<bool> _shown;
    private readonly WinEventProc _proc;
    private IntPtr _hook;
    private int _generation;

    public TopmostKeeper(Func<IntPtr> hwnd, Func<bool> shown)
    {
        _hwnd = hwnd;
        _shown = shown;
        _proc = OnWinEvent; // kept alive for as long as the hook is installed
        if (MiniPlayerPin.IsSupported)
            _hook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, _proc, 0, 0, WinEventOutOfContext);
        Reassert();
    }

    private void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (!MiniPlayerPin.ShouldReassert(hwnd, _hwnd(), pinned: _hook != IntPtr.Zero, shown: _shown()))
            return;
        // A newer foreground change supersedes the late passes of an older one.
        var generation = ++_generation;
        foreach (var delay in MiniPlayerPin.ReassertDelays)
        {
            if (delay == TimeSpan.Zero) { Reassert(); continue; }
            DispatcherTimer.RunOnce(() =>
            {
                if (generation == _generation && _hook != IntPtr.Zero && _shown()) Reassert();
            }, delay);
        }
    }

    private void Reassert()
    {
        var hwnd = _hwnd();
        if (hwnd == IntPtr.Zero || !MiniPlayerPin.IsSupported) return;
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;
        UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
        _generation++;
    }

    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010;

    private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc proc, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
