using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Tmds.DBus.Protocol;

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
/// the compositor's X11 window manager reads the same hint. Not where a desktop-icons
/// window covers that layer (GNOME on Wayland, <see cref="LinuxBelowLayer"/>, GitHub #315).</item>
/// <item>macOS: Avalonia offers no level below normal; reaching NSWindow's level through the
/// native handle is untested there, so Desktop is not offered.</item>
/// </list>
/// </summary>
public static class MiniPlayerLayers
{
    /// <summary>Whether <paramref name="layer"/> does what it says on this platform.</summary>
    public static bool IsSupported(MiniPlayerLayer layer) => IsSupported(layer,
        OperatingSystem.IsWindows(), OperatingSystem.IsLinux(),
        // Asked only for Desktop on Linux: the probe is a D-Bus call on GNOME Wayland sessions.
        linuxBelowReachable: layer == MiniPlayerLayer.Desktop && OperatingSystem.IsLinux() && LinuxBelowLayer.Reachable);

    internal static bool IsSupported(MiniPlayerLayer layer, bool windows, bool linux,
        bool linuxBelowReachable = true) => layer switch
    {
        MiniPlayerLayer.OnTop or MiniPlayerLayer.Normal => true,
        MiniPlayerLayer.Desktop => windows || (linux && linuxBelowReachable),
        _ => false,
    };

    /// <summary>The stored choice where the platform honours it (a settings file synced from
    /// another computer must not leave a dead state). A Desktop the platform cannot do opens as
    /// a normal window, the nearest one that still lets other apps cover it; anything else
    /// unknown opens on top.</summary>
    public static MiniPlayerLayer Effective(MiniPlayerLayer stored) => Effective(stored, IsSupported(stored));

    internal static MiniPlayerLayer Effective(MiniPlayerLayer stored, bool supported) =>
        supported ? stored
        : stored == MiniPlayerLayer.Desktop ? MiniPlayerLayer.Normal
        : MiniPlayerLayer.OnTop;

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
/// Linux: whether a _NET_WM_STATE_BELOW window can be seen AND clicked (GitHub #315, Zorin OS,
/// 1.8.0: "in Desktop mode the mini player becomes unresponsive, doesn't move, can't change
/// songs"). Mutter puts a below window in META_LAYER_BOTTOM (1), between META_LAYER_DESKTOP (0)
/// and META_LAYER_NORMAL (2) (src/x11/window-x11.c get_standalone_layer,
/// src/core/window.c meta_window_get_default_layer, 43.8 and 46.2). The desktop-icons extension
/// (DING, Zorin Desktop Icons) is a full-screen transparent window that takes every click on
/// the desktop. On X11 it is _NET_WM_WINDOW_TYPE_DESKTOP (layer 0, under the mini player). On
/// Wayland it is a plain Wayland window the extension only ever lower()s, which reorders
/// within layer 2 (emulateX11WindowType.js); upstream DING switched to set_type(DESKTOP) only
/// in 2026-09. So on GNOME Wayland the icons window lies over the mini player: it shows
/// through, the icons window gets the clicks. Reproduced 12-16 with mutter 46.2 --wayland
/// --headless: a below XWayland window under a maximized Wayland window got no press, the
/// same window without below did; under mutter --x11 with a DESKTOP-type icons window it did.
/// No window-manager hint puts an X11 window between the two, so Desktop is not offered there.
/// </summary>
public static class LinuxBelowLayer
{
    /// <summary>The desktop-icons extensions (Chromium checks the same four before it puts
    /// shortcuts on a GNOME desktop: web_app_shortcut_linux.cc HasActiveDesktopIconsExtension).</summary>
    internal static readonly string[] DesktopIconsExtensions =
    {
        "ding@rastersoft.com", "gtk4-ding@smedius.gitlab.com", "desktop-icons@csoriano",
        "zorin-desktop-icons@zorinos.com",
    };

    /// <summary>org.gnome.Shell.Extensions state: ACTIVE (named ENABLED before GNOME 45).</summary>
    internal const double ExtensionActive = 1;

    private static bool? _reachable;

    /// <summary>Asked once per run: only GNOME on Wayland pays for a D-Bus call.</summary>
    public static bool Reachable => _reachable ??= Probe();

    /// <summary>GNOME Shell (mutter) as a Wayland compositor: the only session with the problem.
    /// X11 sessions, KDE, Cinnamon, XFCE and other compositors keep Desktop.</summary>
    internal static bool IsGnomeWayland(string? sessionType, string? waylandDisplay, string? currentDesktop)
    {
        var wayland = string.Equals(sessionType, "wayland", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrEmpty(sessionType) && !string.IsNullOrEmpty(waylandDisplay));
        if (!wayland || string.IsNullOrEmpty(currentDesktop)) return false;
        // "GNOME", "ubuntu:GNOME", "zorin:GNOME", "GNOME-Classic:GNOME".
        foreach (var name in currentDesktop.Split(':'))
            if (string.Equals(name.Trim(), "GNOME", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>True when one of the desktop-icons extensions is running.</summary>
    internal static bool CoveredByDesktopIcons(IEnumerable<KeyValuePair<string, double>> extensionStates)
    {
        foreach (var (uuid, state) in extensionStates)
            if (state == ExtensionActive && Array.IndexOf(DesktopIconsExtensions, uuid) >= 0) return true;
        return false;
    }

    /// <summary>The answer from the shell: its extensions (null = the shell did not answer in
    /// time or the bus failed), or <paramref name="noShell"/> when nothing owns org.gnome.Shell.</summary>
    internal static bool Decide(bool gnomeWayland, IReadOnlyList<KeyValuePair<string, double>>? extensions, bool noShell)
    {
        if (!gnomeWayland || noShell) return true;
        // No answer: the icons are on by default on Ubuntu and Zorin, and a player that cannot be
        // clicked is worse than one choice less.
        if (extensions is null) return false;
        return !CoveredByDesktopIcons(extensions);
    }

    private static bool Probe()
    {
        var gnomeWayland = IsGnomeWayland(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"),
            Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
            Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"));
        if (!gnomeWayland) return true;

        IReadOnlyList<KeyValuePair<string, double>>? extensions = null;
        var noShell = false;
        try
        {
            // Off the UI thread: Tmds completes on its own threads, nothing waits on this context.
            var query = Task.Run(ListExtensionsAsync);
            if (query.Wait(TimeSpan.FromSeconds(1)))
                extensions = query.Result;
        }
        catch (AggregateException ex) when (ex.InnerException is DBusErrorReplyException
            { ErrorName: "org.freedesktop.DBus.Error.ServiceUnknown" or "org.freedesktop.DBus.Error.NameHasNoOwner" })
        {
            noShell = true;
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "MiniPlayer.DesktopLayerProbe", ex.GetBaseException().Message);
        }

        var reachable = Decide(gnomeWayland, extensions, noShell);
        DebugLogger.Info(DebugLogger.Category.UI, "MiniPlayer.DesktopLayer",
            noShell ? "GNOME Wayland without GNOME Shell on the bus: Desktop offered"
            : reachable ? "GNOME Wayland, no desktop-icons extension: Desktop offered"
            : extensions is null ? "GNOME Wayland, shell did not answer: Desktop not offered"
            : "GNOME Wayland with a desktop-icons extension (its window covers below windows): Desktop not offered");
        return reachable;
    }

    private static async Task<IReadOnlyList<KeyValuePair<string, double>>> ListExtensionsAsync()
    {
        var address = DBusAddress.Session;
        if (string.IsNullOrEmpty(address)) throw new InvalidOperationException("no session bus");
        using var connection = new DBusConnection(address);
        await connection.ConnectAsync().ConfigureAwait(false);
        return await connection.CallMethodAsync(CreateListExtensionsMessage(connection),
            static (Message message, object? _) =>
            {
                // a{sa{sv}}: uuid -> properties, "state" a double.
                var list = new List<KeyValuePair<string, double>>();
                var reader = message.GetBodyReader();
                var end = reader.ReadDictionaryStart();
                while (reader.HasNext(end))
                {
                    var uuid = reader.ReadString();
                    var props = reader.ReadDictionaryOfStringToVariantValue();
                    if (props.TryGetValue("state", out var state) && state.Type == VariantValueType.Double)
                        list.Add(new(uuid, state.GetDouble()));
                }
                return (IReadOnlyList<KeyValuePair<string, double>>)list;
            }, null).ConfigureAwait(false);
    }

    private static MessageBuffer CreateListExtensionsMessage(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        // On org.gnome.Shell itself: org.gnome.Shell.Extensions is D-Bus activatable and would
        // start the Extensions app (Chromium avoids it the same way).
        writer.WriteMethodCallHeader(destination: "org.gnome.Shell", path: "/org/gnome/Shell",
            @interface: "org.gnome.Shell.Extensions", member: "ListExtensions");
        return writer.CreateMessage();
    }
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
